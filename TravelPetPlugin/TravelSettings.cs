namespace TravelPetIntegration;

/// <summary>
/// 旅行扩展的用户开关。持久化到 VPetLLM 的插件配置（插件名 travel_pet），
/// 关闭某能力后模型的工具调用会被直接拒绝，系统提示也不再暗示该能力。
/// </summary>
public sealed class TravelSettings
{
    /// <summary>允许模型自主选择路遇和剧情选项。关闭后只推送事件并要求用户自己决定。</summary>
    public bool AutoChoose { get; set; } = true;

    /// <summary>允许模型购买旅行商店道具和普通食品。</summary>
    public bool AllowBuy { get; set; } = true;

    /// <summary>允许模型出发、返回、暂停和继续旅行。</summary>
    public bool AllowDrive { get; set; } = true;

    /// <summary>允许模型喂食和使用旅行道具。</summary>
    public bool AllowUseItem { get; set; } = true;

    /// <summary>允许模型打开 DLC 的地图、商店、背包、剧情和商店窗口。</summary>
    public bool AllowOpenWindow { get; set; } = true;

    /// <summary>允许模型主动接收旅行事件推送。</summary>
    /// <summary>Allows AI to use bank deposits/loans (deposit, withdraw, claim interest, fixed deposits, loans).</summary>
    public bool AllowBank { get; set; } = true;

    /// <summary>Allows AI to trade stocks (place/cancel orders, sync fills). Quotes remain readable regardless.</summary>
    public bool AllowStock { get; set; } = true;

    public bool AllowStockAutoWatch { get; set; } = true;

    internal const int DefaultStockPollIntervalSeconds = 30;
    // DispatcherTimer 的间隔上限以 Int32 毫秒表示。
    internal const int MaxStockPollIntervalSeconds = int.MaxValue / 1000;
    private int _stockPollIntervalSeconds = DefaultStockPollIntervalSeconds;

    public int StockPollIntervalSeconds
    {
        get => _stockPollIntervalSeconds;
        set => _stockPollIntervalSeconds = value is >= 1 and <= MaxStockPollIntervalSeconds
            ? value
            : DefaultStockPollIntervalSeconds;
    }

    /// <summary>Allows AI to sell owned travel shop items back for cash at a discounted resale price.</summary>
    public bool AllowSell { get; set; } = true;

    public bool PushEvents { get; set; } = true;
}
