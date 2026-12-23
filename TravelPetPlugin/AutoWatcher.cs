using System.Windows.Threading;
using VPetLLM.Core.Abstractions.Models;

namespace TravelPetIntegration;

internal sealed class AutoWatcher(
    TravelSession session, object dlc, object service, string code, double buyBelow, double sellAbove, int qty)
{
    private volatile DispatcherTimer? _timer;
    private volatile bool _stopped;
    private bool _running;

    internal void Start(int intervalSeconds)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(intervalSeconds) };
        timer.Tick += OnTick;
        _timer = timer;
        timer.Start();
        // 卸载可在后台线程与启动同时发生。
        if (_stopped) Stop();
    }

    internal void SetInterval(int intervalSeconds)
    {
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        if (_timer is { } timer && timer.Interval != interval) timer.Interval = interval;
    }

    internal void Stop()
    {
        _stopped = true;
        if (_timer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnTick;
        }
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_running || _stopped) return;
        _running = true;
        try { await TickOnceAsync(); }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("TravelPet auto_watch: {0}", ex.Message); }
        finally { _running = false; }
    }

    internal readonly record struct TickResult(double Price, string Action, string Detail, ToolExecutionStatus Status, object? Data = null);

    internal async Task<TickResult> TickOnceAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_stopped || !session.StockTradingAllowed(dlc, service))
            return new(0, "blocked", "旅行存档、股市开关或 Steam 登录状态不允许自动交易。", ToolExecutionStatus.Rejected);

        double price;
        try { price = await session.LatestPriceAsync(dlc, code, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(0, "quote_failed", ex.Message, ToolExecutionStatus.Failed);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (_stopped || !session.StockTradingAllowed(dlc, service))
            return new(price, "blocked", "已停止自动交易或交易状态已改变。", ToolExecutionStatus.Rejected);
        if (!double.IsFinite(price) || price <= 0)
            return new(0, "noquote", "暂无该股票行情。", ToolExecutionStatus.Rejected);

        if (sellAbove > 0 && price >= sellAbove)
        {
            var result = await session.TryTradeAsync(dlc, service, code, isBuy: false, sellAbove, qty, cancellationToken);
            return new(price, "sell", result.Message, result.Status, result.Data);
        }
        if (buyBelow > 0 && price <= buyBelow)
        {
            var result = await session.TryTradeAsync(dlc, service, code, isBuy: true, buyBelow, qty, cancellationToken);
            return new(price, "buy", result.Message, result.Status, result.Data);
        }
        return new(price, "hold", $"现价 {price:0.00} 未触发阈值。", ToolExecutionStatus.Succeeded);
    }
}

internal sealed partial class TravelSession
{
    internal void ApplyAutoWatchSettings()
    {
        if (!Settings.AllowStock || !Settings.AllowStockAutoWatch)
            StopAutoWatch();
        else
            ActiveWatch?.SetInterval(Settings.StockPollIntervalSeconds);
    }
}
