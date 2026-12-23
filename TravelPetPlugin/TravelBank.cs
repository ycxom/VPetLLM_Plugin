using System.Collections;
using System.Reflection;
using System.Text.Json;
using VPetLLM.Core.Abstractions.Models;

namespace TravelPetIntegration;

/// <summary>
/// TravelPet DLC 银行/股市（官方 ver#63 新增）动作。存贷为纯本地逻辑，可直接调用；
/// 股市下单遵循 DLC 的「本地先行冻结 → 服务器撮合 → 交付同步」链路，只有正式版 Steam 才可鉴权下单，
/// 行情（Market/Detail）走普通 GET，Demo/非 Steam 也能只读盯盘。
/// 所有读写都经反射落到 DLC 的 TravelBankService / TravelBankClient，与原生银行窗口保持一致。
/// 约定：dlc = DLC 主插件对象；service = travel（TravelService，其 .Bank 为 TravelBankService）。
/// </summary>
internal sealed partial class TravelSession
{
    /// <summary>取 DLC 的 TravelBankService（travel.Bank）。</summary>
    private object BankService(object service)
    {
        var bank = Get(service, "Bank");
        if (bank is null) throw new InvalidOperationException("DLC 银行服务尚未就绪，请等待 TravelPet 存档加载完成。");
        return bank;
    }

    /// <summary>取 DLC 的 TravelBankClient；未创建时触发 OpenBank 懒建。</summary>
    private object BankClient(object dlc)
    {
        var client = Field(dlc, "bankClient");
        if (client is not null) return client;
        try { Call(dlc, "OpenBank"); } catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException) { }
        return Field(dlc, "bankClient")
            ?? throw new InvalidOperationException("银行股市客户端尚未初始化，请先在游戏内打开一次银行窗口再让我操作股市。");
    }

    // ── 只读状态 ────────────────────────────────────────────────────────

    /// <summary>银行总览：等级额度、活期/定期/贷款/股市持仓与今日盈亏，供 AI 决策与盯盘。</summary>
    private string BankStatus(object dlc, object service)
    {
        var bank = BankService(service);
        var save = Get(bank, "Save")!;
        var client = TryClient(dlc);

        var deposits = ((IEnumerable?)Get(save, "Deposits"))?.Cast<object>()
            .Select(d => new
            {
                id = Text(d, "Id"),
                principal = Round(Get(d, "Principal")),
                termDays = Get(d, "TermDays"),
                matured = Get(d, "Matured") is true,
                accruedInterest = Round(Get(d, "AccruedInterest")),
                preview = PreviewFixed(bank, d)
            }).ToArray();

        var holdings = ((IDictionary?)Get(save, "Holdings"))?.Keys.Cast<object>()
            .Select(code => code.ToString()!)
            .Where(code => Convert.ToInt32(Call(bank, "GetTotalShares", code) ?? 0) > 0)
            .Select(code => new
            {
                code,
                shares = Call(bank, "GetTotalShares", code),
                avgCost = Round(Call(bank, "GetAverageBuyPrice", code)),
                avgSell = Round(Call(bank, "GetAverageSellPrice", code))
            }).ToArray();

        var pending = ((IEnumerable?)Get(save, "PendingOrders"))?.Cast<object>()
            .Select(o => new
            {
                opId = Text(o, "OpId"),
                orderId = Get(o, "ServerOrderId"),
                code = Text(o, "CompanyCode"),
                isBuy = Get(o, "IsBuy") is true,
                limitPrice = Get(o, "LimitPrice"),
                qty = Get(o, "Qty"),
                filledQty = Get(o, "FilledQty"),
                frozenMoney = Round(Get(o, "FrozenMoney")),
                frozenShares = Get(o, "FrozenShares")
            }).ToArray();

        var result = new Dictionary<string, object?>
        {
            ["dataEnabled"] = Get(bank, "DataEnabled") is true,
            ["money"] = Round(Get(bank, "AvailableMoney")),
            ["level"] = Get(bank, "PetLevel"),
            ["levelMax"] = Get(bank, "PetLevelMax"),
            ["loans"] = new
            {
                hasActiveLoan = Get(bank, "HasActiveLoan") is true,
                principal = Round(Get(save, "LoanPrincipal")),
                totalRepaid = Round(Get(save, "LoanTotalRepaid")),
                starterUsed = Get(save, "StarterLoanUsed") is true,
                personalQuota = Round(Get(bank, "PersonalLoanQuota")),
                reserveLine = Round(Get(bank, "LoanReserveLine")),
                guarantorSteamId = Get(save, "GuarantorSteamId"),
                guaranteePendingRelease = Get(save, "GuaranteePendingRelease") is true
            },
            ["savings"] = new
            {
                totalPrincipal = Round(Get(bank, "TotalSavingsPrincipal")),
                limit = Round(Get(bank, "TotalSavingsLimit")),
                hasSavings = Get(bank, "HasSavings") is true,
                demandPrincipal = Round(Get(save, "DemandPrincipal")),
                demandAccrued = Round(Get(save, "DemandAccruedInterest")),
                demandClaimable = Round(Call(bank, "PreviewDemandInterest")),
                pendingWholePreview = Round(Call(bank, "PreviewPendingSavingsInterest")),
                deposits,
                fixedTerms = FixedTermOptions(bank)
            },
            ["stock"] = new
            {
                needAuth = client is null || !CanAuth(client),
                authReason = client is null ? null : SafeAuthReason(client),
                tradeQuota = Round(Get(bank, "StockTradeQuota")),
                bindingId = Text(save, "StockBindingId"),
                lastDeliverySeq = Get(save, "LastDeliverySeq"),
                syncMismatch = Get(bank, "StockSyncMismatch") is true,
                holdings,
                pending,
                todayProfit = Round(Get(bank, "TodayProfit")),
                monthProfit = Round(Get(bank, "MonthProfit")),
                dailyProfit = DailySeries(bank)
            }
        };
        return JsonSerializer.Serialize(result, Json);
    }

    private object? TryClient(object dlc)
    {
        try { return Field(dlc, "bankClient"); } catch { return null; }
    }

    private static object[] FixedTermOptions(object bank)
    {
        // 真实 DLC 把定期档位放在静态字段 FixedTerms，不是实例属性。
        var terms = bank.GetType().GetField("FixedTerms", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)
            ?.GetValue(null) as IEnumerable;
        if (terms is null) return [];
        return terms.Cast<object>().Select(t => (object)new
        {
            termDays = Get(t, "TermDays"),
            label = Text(t, "Label"),
            onlineRatePerDay = Get(t, "OnlineRate"),
            offlineRatePerDay = Get(t, "OfflineRate")
        }).ToArray();
    }

    private static object? PreviewFixed(object bank, object deposit)
    {
        try
        {
            var p = Call(bank, "PreviewFixedDeposit", deposit);
            if (p is null) return null;
            return new
            {
                remainingSeconds = Round2(Tup(p, "Item1")),
                previewInterest = Round(Tup(p, "Item2")),
                maturedNow = Tup(p, "Item3") is true
            };
        }
        catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException or NullReferenceException) { return null; }
    }

    // 读 CanAuthenticate：该属性在真实 Steam 版 host 才可求值；本仓库的 Interface 版本缺 IMainWindow.SteamAppId，
    // 求值会抛 MissingMethodException。这里吞掉异常按“未鉴权”处理，避免读次状态即崩溃。
    private static bool CanAuth(object client)
    {
        try { return Get(client, "CanAuthenticate") is true; }
        catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException or NullReferenceException) { return false; }
    }

    private static string? SafeAuthReason(object client)
    {
        try { return Text(client, "AuthUnavailableReason"); }
        catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException or NullReferenceException) { return null; }
    }

    private static object[] DailySeries(object bank)
    {
        try
        {
            var series = Call(bank, "GetDailyProfitSeries", 14) as IEnumerable;
            if (series is null) return [];
            return series.Cast<object>().Select(s => (object)new { date = Tup(s, "Item1")?.ToString() ?? "", profit = Round(Tup(s, "Item2")) }).ToArray();
        }
        catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException or NullReferenceException) { return []; }
    }

    // ── 贷款 ────────────────────────────────────────────────────────────

    private string LoanPreview(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var save = Get(bank, "Save")!;
        var stateValue = Get(service, "State");
        var canStarter = stateValue is not null && Call(bank, "CanApplyStarterLoan", stateValue) is true;
        object? starter = null;
        if (canStarter && Call(bank, "PreviewStarterLoan") is { } sp) starter = LoanOffer(sp);
        object? normal = null;
        if (double.TryParse(args.GetValueOrDefault("principal", ""), out var principal) && principal > 0
            && Call(bank, "PreviewNormalLoan", principal) is { } np) normal = LoanOffer(np);
        return JsonSerializer.Serialize(new
        {
            hasActiveLoan = Get(bank, "HasActiveLoan") is true,
            principal = Round(Get(save, "LoanPrincipal")),
            personalQuota = Round(Get(bank, "PersonalLoanQuota")),
            starterAvailable = canStarter,
            starter,
            normal,
            note = Get(bank, "HasActiveLoan") is true ? "有未结清贷款时不能存款或买股；请先还清。" : "贷款无利息成本，只需归还本金；随贷物资免费赠送。",
            travelState = Text(service, "State")
        }, Json);
    }

    private static object LoanOffer(object p) => new
    {
        principal = Round(Get(p, "Principal")),
        oldDebtSubsidy = Round(Get(p, "OldDebtSubsidy")),
        supplyCost = Round(Get(p, "SupplyCost")),
        netCash = Round(Get(p, "NetCash")),
        balanceAfter = Round(Get(p, "BalanceAfter")),
        estimatedSupplyHours = Round2(Get(p, "EstimatedSupplyHours")),
        supplies = ((IEnumerable?)Get(p, "Supplies"))?.Cast<object>().Select(s => new
        {
            name = Text(s, "Name"),
            count = Get(s, "Count"),
            subtotal = Round(Get(s, "Subtotal"))
        }).ToArray() ?? []
    };

    private string LoanApplyStarter(object service)
    {
        var bank = BankService(service);
        var stateValue = Get(service, "State")
            ?? throw new InvalidOperationException("无法读取当前旅行状态。");
        var preview = Call(bank, "ApplyStarterLoan", stateValue)
            ?? throw new InvalidOperationException("首航周转金办理失败。");
        return RenderBank(service, $"已办理首航周转金。本金 {Round(Get(preview, "Principal"))}，净到账 {Round(Get(preview, "NetCash"))}，旧账补助 {Round(Get(preview, "OldDebtSubsidy"))}，余额 {Round(Get(preview, "BalanceAfter"))}。");
    }

    private string LoanApply(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var principal = ParseAmount(args, "principal");
        long guarantor = long.TryParse(args.GetValueOrDefault("guarantor", ""), out var g) ? g : 0;
        var opId = args.GetValueOrDefault("opId", "") ?? "";
        double addQuota = double.TryParse(args.GetValueOrDefault("addQuota", ""), out var a) ? a : 0;
        var preview = Call(bank, "CommitNormalLoan", principal, guarantor, opId, addQuota)
            ?? throw new InvalidOperationException("贷款办理失败。");
        return RenderBank(service, $"已贷款 {Round(Get(preview, "Principal"))}，净到账 {Round(Get(preview, "NetCash"))}，余额 {Round(Get(preview, "BalanceAfter"))}。");
    }

    private string LoanRepay(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var amount = ParseAmount(args, "amount");
        var repaid = Call(bank, "RepayLoan", amount);
        var save = Get(bank, "Save")!;
        var tail = Get(bank, "HasActiveLoan") is true ? $"剩余本金 {Round(Get(save, "LoanPrincipal"))}。" : "贷款已结清。";
        return RenderBank(service, $"已还款 {Round(repaid)}，{tail}");
    }

    // ── 储蓄 ────────────────────────────────────────────────────────────

    private string SavingPreview(object service)
    {
        var bank = BankService(service);
        var save = Get(bank, "Save")!;
        return JsonSerializer.Serialize(new
        {
            totalPrincipal = Round(Get(bank, "TotalSavingsPrincipal")),
            limit = Round(Get(bank, "TotalSavingsLimit")),
            demandPrincipal = Round(Get(save, "DemandPrincipal")),
            demandAccrued = Round(Get(save, "DemandAccruedInterest")),
            demandClaimable = Round(Call(bank, "PreviewDemandInterest")),
            pendingWholePreview = Round(Call(bank, "PreviewPendingSavingsInterest")),
            hasActiveLoan = Get(bank, "HasActiveLoan") is true,
            fixedTerms = FixedTermOptions(bank),
            deposits = ((IEnumerable?)Get(save, "Deposits"))?.Cast<object>().Select(d => new
            {
                id = Text(d, "Id"),
                principal = Round(Get(d, "Principal")),
                termDays = Get(d, "TermDays"),
                matured = Get(d, "Matured") is true,
                accruedInterest = Round(Get(d, "AccruedInterest")),
                preview = PreviewFixed(bank, d)
            }).ToArray(),
            note = Get(bank, "HasActiveLoan") is true ? "有未结清贷款时不能存款或开定期。" : "活期在线 0.2%/天、离线 0.02%/天；定期越长收益越高。"
        }, Json);
    }

    private string DepositDemand(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var amount = ParseAmount(args, "amount");
        Call(bank, "DepositDemand", amount);
        return RenderBank(service, $"已存入活期 {amount:N2}，余额 {Round(Get(bank, "AvailableMoney"))}。");
    }

    private string WithdrawDemand(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var amount = ParseAmount(args, "amount");
        Call(bank, "WithdrawDemand", amount);
        return RenderBank(service, $"已从活期取出 {amount:N2}，余额 {Round(Get(bank, "AvailableMoney"))}。");
    }

    private string ClaimInterest(object service)
    {
        var bank = BankService(service);
        var interest = Call(bank, "ClaimDemandInterest");
        return RenderBank(service, $"已领取活期利息 {Round(interest)}，余额 {Round(Get(bank, "AvailableMoney"))}。");
    }

    private string OpenFixed(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var amount = ParseAmount(args, "amount");
        var term = int.TryParse(args.GetValueOrDefault("term", ""), out var t) ? t : 0;
        if (term <= 0) throw new ArgumentException("请用 term 指定定期期限（天），可用值见 saving_preview 的 fixedTerms。");
        var record = Call(bank, "OpenFixedDeposit", amount, term)
            ?? throw new InvalidOperationException("开定期失败。");
        return RenderBank(service, $"已开定期 {term} 天，本金 {Round(Get(record, "Principal"))}，单号 {Text(record, "Id")}。");
    }

    private string RedeemFixed(object service, Dictionary<string, string> args)
    {
        var bank = BankService(service);
        var id = args.GetValueOrDefault("id", "");
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("请用 id 指定要支取的定期单号（见 saving_preview）。");
        var r = Call(bank, "RedeemFixedDeposit", id);
        if (r is null) return "没找到该定期存单。";
        var early = Tup(r, "Item3") is true;
        return RenderBank(service, early
            ? $"已提前支取定期 {id}，仅退回本金 {Round(Tup(r, "Item1"))}，放弃利息。"
            : $"已到期领取定期 {id}，本金 {Round(Tup(r, "Item1"))}，利息 {Round(Tup(r, "Item2"))}。");
    }

    // ── 股市 ────────────────────────────────────────────────────────────

    /// <summary>盯盘：拉行情快照，结合本地持仓算市值/浮盈/今日盈亏。普通 GET，无需鉴权。</summary>
    private async Task<ToolExecutionResult> MarketWatch(object dlc, object service, Dictionary<string, string> args,
        bool structured, CancellationToken cancellationToken)
    {
        var bank = BankService(service);
        var client = structured ? TryClient(dlc) : BankClient(dlc);
        if (client is null) return new(ToolExecutionStatus.Failed, "股市客户端尚未就绪。");
        var r = await InvokeAsync(client, "GetMarketAsync", cancellationToken);
        if (Get(r, "Ok") is not true) return ApiFailure("拉取行情失败", r, mutating: false);
        var snap = Get(r, "Data")!;
        var storype = ((IEnumerable?)Get(snap, "Stocks"))?.Cast<object>().ToArray() ?? [];
        var stocks = storype;
        // 反射调用 Compute* 需要强类型 IReadOnlyList<StockQuoteItem>；object[] 不能直接赋值。
        var quotes = TypedList(storype, "VPet.TravelPet.Services.StockQuoteItem");
        var filter = args.GetValueOrDefault("code", "") ?? "";
        var rows = stocks
            .Where(s => filter.Length == 0 || Text(s, "Code") == filter || Text(s, "Name").Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Select(s => new
            {
                code = Text(s, "Code"),
                name = Text(s, "Name"),
                refPrice = Round(Get(s, "RefPrice")),
                prevRef = Round(Get(s, "PrevRefPrice")),
                last = Round(Get(s, "LastTradePrice")),
                changePct = ChangePct(s),
                npcDir = Get(s, "NpcDirection"),
                band = Get(s, "BandLimit"),
                refresh = Text(s, "RefreshIntervalLabel")
            }).ToArray();

        var recent = ((IEnumerable?)Get(snap, "RecentTrades"))?.Cast<object>().TakeLast(10)
            .Select(t => new
            {
                code = Text(t, "CompanyCode"),
                isBuy = Get(t, "IsBuy"),
                price = Round(Get(t, "Price")),
                qty = Get(t, "Qty"),
                trader = Text(t, "TraderName"),
                atUtc = Get(t, "MatchedUtc")
            }).ToArray();

        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            nextMatchUtc = Get(snap, "NextMatchUtc"),
            marketValue = Round(Call(bank, "ComputePortfolioMarketValue", quotes)),
            unrealizedPnl = Round(Call(bank, "ComputePortfolioUnrealizedPnl", quotes)),
            liveTodayProfit = Round(Call(bank, "ComputeLiveTodayProfit", quotes)),
            liveMonthProfit = Round(Call(bank, "ComputeLiveMonthProfit", quotes)),
            tradeQuota = Round(Get(bank, "StockTradeQuota")),
            stocks = rows,
            recentTrades = recent,
            needAuth = !CanAuth(client),
            note = "下单需正式版 Steam 鉴权；price 参考 refPrice，qty 为股数。"
        });
    }

    private async Task<ToolExecutionResult> StockDetail(object dlc, Dictionary<string, string> args,
        bool structured, CancellationToken cancellationToken)
    {
        var client = structured ? TryClient(dlc) : BankClient(dlc);
        if (client is null) return new(ToolExecutionStatus.Failed, "股市客户端尚未就绪。");
        var code = args.GetValueOrDefault("code", "");
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("请用 code 指定股票代码。");
        var r = await InvokeAsync(client, "GetStockDetailAsync", code, cancellationToken);
        if (Get(r, "Ok") is not true) return ApiFailure("拉取股票详情失败", r, mutating: false);
        var d = Get(r, "Data")!;
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            code,
            days = ((IEnumerable?)Get(d, "Days"))?.Cast<object>().TakeLast(14).Select(x => new
            {
                date = Text(x, "StatDate"),
                value = Round(Get(x, "Value")),
                changePct = Round(Get(x, "ChangePct")),
                accounts = Get(x, "Accounts"),
                text = Text(x, "SummaryText")
            }).ToArray(),
            points = ((IEnumerable?)Get(d, "IntradayPoints"))?.Cast<object>().TakeLast(30).Select(x => new
            {
                atUtc = Get(x, "BucketUtc"),
                price = Round(Get(x, "Price")),
                refPrice = Round(Get(x, "RefPrice")),
                volume = Get(x, "Volume")
            }).ToArray()
        });
    }

    // ── 限价单 / 批量 / 自动盯盘套利 ──────────────────────────────────────

    /// <summary>
    /// 按指定价格提交 DLC 原生当日限价单。
    /// </summary>
    private async Task<ToolExecutionResult> PlaceLimitOrder(object dlc, object service, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var code = Required(args, "code");
        var side = Required(args, "side").Trim().ToLowerInvariant();
        if (side is not ("buy" or "sell")) throw new ArgumentException("side 只能是 buy 或 sell。");
        var tif = (args.GetValueOrDefault("tif", "day") ?? "day").Trim().ToLowerInvariant();
        if (tif != "day" || args.ContainsKey("expireDays"))
            throw new ArgumentException("DLC 仅支持 tif=day 的限价单，不支持自定义有效期。");
        var price = ParseAmount(args, "price");
        var qty = int.TryParse(args.GetValueOrDefault("qty", ""), out var q) && q > 0 ? q : throw new ArgumentException("请用 qty 指定股数（正整数）。");

        var placed = await Trade(dlc, service, args, isBuy: side == "buy", cancellationToken);
        if (placed.Status != ToolExecutionStatus.Succeeded) return placed.ToResult();

        var text = JsonSerializer.Serialize(new
        {
            accepted = true,
            limitOrder = side == "buy" ? "buy" : "sell",
            code, price, qty, tif,
            placed.Receipt.opId, placed.Receipt.orderId,
            next = "当日限价单已提交，撮合为异步；稍后用 stock_sync 同步成交。"
        }, Json);
        return new(placed.Status, text, placed.Receipt);
    }

    /// <summary>
    /// 一次下多张限价单。orders 用分号分隔，每项 code:side:price:qty。
    /// 逐单调用 Trade，汇总成功与失败，不因一张失败而中断其余。
    /// </summary>
    private async Task<ToolExecutionResult> BatchTrade(object dlc, object service, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var raw = Required(args, "orders");
        var specs = raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (specs.Length == 0) throw new ArgumentException("orders 至少包含一张单：code:side:price:qty;…");
        if (specs.Length > 20) throw new ArgumentException("一次最多批量 20 张单。");
        var results = new List<object>();
        var orders = new List<BatchOrderReceipt>(specs.Length);
        foreach (var spec in specs)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                orders.Add(new(orders.Count + 1, spec, "not_attempted", "调用已取消，本单未提交。", null));
                continue;
            }

            var parts = spec.Split(':', StringSplitOptions.TrimEntries);
            TradeOutcome placed;
            try
            {
                if (parts.Length != 4) throw new ArgumentException("格式应为 code:side:price:qty");
                var side = parts[1].ToLowerInvariant();
                if (side is not ("buy" or "sell")) throw new ArgumentException("side 只能是 buy/sell");
                var one = new Dictionary<string, string> { ["code"] = parts[0], ["price"] = parts[2], ["qty"] = parts[3] };
                placed = await Trade(dlc, service, one, isBuy: side == "buy", cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                orders.Add(new(orders.Count + 1, spec, "not_attempted", "调用已取消，本单未提交。", null));
                continue;
            }
            catch (ArgumentException ex)
            {
                orders.Add(new(orders.Count + 1, spec, "rejected", ex.Message, null));
                results.Add(new { spec, ok = false, error = ex.Message });
                continue;
            }
            catch (Exception ex)
            {
                orders.Add(new(orders.Count + 1, spec, "failed", ex.Message, null));
                results.Add(new { spec, ok = false, error = ex.Message });
                continue;
            }

            var orderStatus = placed.Receipt.errorCode == "cancelled_before_dispatch" && placed.Status != ToolExecutionStatus.Partial
                ? "not_attempted" : StatusName(placed.Status);
            var summary = placed.Status == ToolExecutionStatus.Succeeded ? "已受理，待同步成交。" : placed.Message;
            orders.Add(new(orders.Count + 1, spec, orderStatus, summary, placed.Receipt));
            if (placed.Receipt.accepted is true)
                results.Add(new { spec, ok = true, placed.Receipt.opId, placed.Receipt.orderId });
            else
                results.Add(new { spec, ok = false, error = placed.Message });
        }
        var accepted = orders.Count(order => order.receipt?.accepted == true);
        var notAttempted = orders.Count(order => order.status == "not_attempted");
        var status = orders.All(order => order.status == "succeeded") ? ToolExecutionStatus.Succeeded :
            accepted > 0 || orders.Any(order => order.status == "partial") ? ToolExecutionStatus.Partial :
            orders.Any(order => order.status == "unknown") ? ToolExecutionStatus.Unknown :
            orders.Any(order => order.status == "failed") ? ToolExecutionStatus.Failed : ToolExecutionStatus.Rejected;
        var note = notAttempted > 0 ? "调用已取消，已提交的委托仍需用 stock_sync 核对。" :
            "批量单均为异步撮合；随后用 stock_sync 同步成交。";
        var text = JsonSerializer.Serialize(new
        {
            submitted = results.Count,
            accepted,
            results,
            next = note
        }, Json);
        return new(status, text, new { total = orders.Count, accepted, notAttempted, orders });
    }

    private static string StatusName(ToolExecutionStatus status) => status.ToString().ToLowerInvariant();

    private sealed record BatchOrderReceipt(int index, string spec, string status, string message, TradeReceipt? receipt);

    /// <summary>
    /// 自动盯盘套利：围绕 buyBelow/sellAbove 由插件按间隔轮询行情，
    /// 现价 ≤ buyBelow 时自动买入、≥ sellAbove 时自动卖出，并自动 stock_sync。
    /// once=true 只跑一遍立即返回；否则交给 ActiveWatch 后台定时器持续执行。
    /// </summary>
    private async Task<ToolExecutionResult> AutoWatch(object dlc, object service, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var code = Required(args, "code").Trim().ToUpperInvariant();
        var buyBelow = args.ContainsKey("buyBelow") ? ParseAmount(args, "buyBelow") : 0d;
        var sellAbove = args.ContainsKey("sellAbove") ? ParseAmount(args, "sellAbove") : 0d;
        if (buyBelow <= 0 && sellAbove <= 0) throw new ArgumentException("至少要给 buyBelow 或 sellAbove 之一。");
        if (buyBelow > 0 && sellAbove > 0 && sellAbove <= buyBelow)
            throw new ArgumentException("sellAbove 应大于 buyBelow，否则会买完立刻卖出自相矛盾。");
        var qty = int.TryParse(args.GetValueOrDefault("qty", ""), out var q) && q > 0 ? q : throw new ArgumentException("请用 qty 指定每次下单股数。");
        var once = (args.GetValueOrDefault("once", "") ?? "").Trim().ToLowerInvariant() is "true" or "1" or "yes";

        var watch = new AutoWatcher(this, dlc, service, code, buyBelow, sellAbove, qty);
        if (!once)
        {
            if (!Settings.AllowStockAutoWatch) return new(ToolExecutionStatus.Rejected, "已在旅行设置中关闭后台自动盯盘。");
            if (!StockTradingAllowed(dlc, service)) return new(ToolExecutionStatus.Rejected, "自动交易需要启用股市功能并登录正式版 Steam。");
            cancellationToken.ThrowIfCancellationRequested();
            var intervalSeconds = Settings.StockPollIntervalSeconds;
            StopAutoWatch();
            ActiveWatch = watch;
            watch.Start(intervalSeconds);
            return JsonResult(ToolExecutionStatus.Succeeded, new
            {
                watching = true,
                code, buyBelow, sellAbove, qty,
                intervalSeconds,
                note = "已在后台开始自动盯盘套利：现价≤buyBelow 自动买入、≥sellAbove 自动卖出并同步成交。再次调用 action=auto_watch 可改参数，关闭后台自动盯盘、股市操作或插件即可停止。"
            });
        }
        var tick = await watch.TickOnceAsync(cancellationToken);
        var text = JsonSerializer.Serialize(new
        {
            code, buyBelow, sellAbove, qty,
            checkedOnce = true,
            lastPrice = tick.Price,
            action = tick.Action,
            detail = tick.Detail
        }, Json);
        return new(tick.Status, text, new { code, buyBelow, sellAbove, qty, lastPrice = tick.Price, action = tick.Action,
            detail = tick.Detail, outcome = tick.Data });
    }

    /// <summary>该插件实例的后台自动盯盘器；首次进入股市自动套利时惰性创建。</summary>
    private AutoWatcher? ActiveWatch;

    // 供 AutoWatcher 后台轮询使用的公共辅助（反射落到 DLC，不注入 DLC 程序集）。
    internal bool StockTradingAllowed(object dlc, object service)
    {
        return Settings?.AllowStock == true && Field(dlc, "ending") is not true &&
            ReferenceEquals(Field(dlc, "travel"), service) && Get(service, "DataEnabled") is true &&
            Field(dlc, "bankClient") is { } client && CanAuth(client);
    }

    /// <summary>插件卸载时停止后台盯盘器。</summary>
    internal void StopAutoWatch() => Interlocked.Exchange(ref ActiveWatch, null)?.Stop();

    /// <summary>拉最新现价（LastTradePrice，回退 RefPrice）。普通 GET，无需鉴权。</summary>
    internal async Task<double> LatestPriceAsync(object dlc, string code, CancellationToken cancellationToken)
    {
        var client = BankClient(dlc);
        var r = await InvokeAsync(client, "GetMarketAsync", cancellationToken);
        if (Get(r, "Ok") is not true) throw new InvalidOperationException(ApiError("拉取行情失败", r));
        var stocks = ((IEnumerable?)Get(Get(r, "Data")!, "Stocks"))?.Cast<object>() ?? [];
        foreach (var s in stocks)
        {
            if (Text(s, "Code").Equals(code, StringComparison.OrdinalIgnoreCase))
            {
                var last = Convert.ToDouble(Get(s, "LastTradePrice") ?? 0d);
                return last > 0 ? last : Convert.ToDouble(Get(s, "RefPrice") ?? 0d);
            }
        }
        return 0;
    }

    /// <summary>按阈值自动下单一笔并立即 stock_sync，返回中文结果摘要供日志。</summary>
    internal async Task<ToolExecutionResult> TryTradeAsync(object dlc, object service, string code, bool isBuy, double price, int qty,
        CancellationToken cancellationToken)
    {
        var args = new Dictionary<string, string> { ["action"] = "buy_stock", ["code"] = code, ["price"] = price.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), ["qty"] = qty.ToString() };
        try
        {
            var placed = await Trade(dlc, service, args, isBuy, cancellationToken);
            if (placed.Status != ToolExecutionStatus.Succeeded) return placed.ToResult();

            var prefix = $"{(isBuy ? "自动买入" : "自动卖出")} {code} {qty}@{price:0.00}：已受理";
            if (cancellationToken.IsCancellationRequested)
                return new(ToolExecutionStatus.Partial, $"{prefix}；同步尚未开始。", new { order = placed.Receipt, sync = "not_attempted" });

            ToolExecutionResult sync;
            try { sync = await StockSync(dlc, service, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new(ToolExecutionStatus.Partial, $"{prefix}；同步尚未开始。", new { order = placed.Receipt, sync = "not_attempted" });
            }
            catch (Exception ex)
            {
                sync = new(ToolExecutionStatus.Failed, ex.Message);
            }
            return new(sync.Status == ToolExecutionStatus.Succeeded ? ToolExecutionStatus.Succeeded : ToolExecutionStatus.Partial,
                $"{prefix}；同步：{sync.Message}", new { order = placed.Receipt, sync = new { status = StatusName(sync.Status), sync.Message, sync.Data } });
        }
        catch (ArgumentException ex) { return new(ToolExecutionStatus.Rejected, ex.Message); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(ToolExecutionStatus.Failed, $"{(isBuy ? "自动买入" : "自动卖出")} {code} 失败：{ex.Message}");
        }
    }

    private sealed record TradeReceipt(string code, string side, double price, int qty, bool? accepted = null,
        string? opId = null, long? orderId = null, int? serverStatus = null, int? filledQty = null,
        double? fillPrice = null, bool? settlementPending = null, string? errorCode = null);

    private sealed record TradeOutcome(ToolExecutionStatus Status, string Message, TradeReceipt Receipt)
    {
        public ToolExecutionResult ToResult() => new(Status, Message, Receipt);
    }

    /// <summary>本地冻结后提交委托；明确拒绝时释放冻结，结果不明时保留委托记录供同步核对。</summary>
    private async Task<TradeOutcome> Trade(object dlc, object service, Dictionary<string, string> args, bool isBuy,
        CancellationToken cancellationToken)
    {
        var code = args.GetValueOrDefault("code", "");
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("请用 code 指定股票代码。");
        var price = ParseAmount(args, "price");
        var qty = int.TryParse(args.GetValueOrDefault("qty", ""), out var q) ? q : 0;
        if (qty <= 0) throw new ArgumentException("请用 qty 指定股数（正整数）。");
        code = code.Trim().ToUpperInvariant();
        var receipt = new TradeReceipt(code, isBuy ? "buy" : "sell", price, qty);
        cancellationToken.ThrowIfCancellationRequested();
        if (Blocked(isBuy ? "buy_stock" : "sell_stock") is { } blocked)
            return new(ToolExecutionStatus.Rejected, blocked, receipt with { accepted = false });
        if (Field(dlc, "ending") is true || !ReferenceEquals(Field(dlc, "travel"), service))
            return new(ToolExecutionStatus.Rejected, "旅行存档已切换，本单未提交。", receipt with { accepted = false });
        var bank = BankService(service);
        var client = BankClient(dlc);
        if (!CanAuth(client))
            return new(ToolExecutionStatus.Rejected, $"股市交易需要正式版 Steam 登录：{SafeAuthReason(client)}", receipt with { accepted = false });

        var save = Get(bank, "Save")!;
        var pendingOrders = (IList)Get(save, "PendingOrders")!;
        var previousCount = pendingOrders.Count;
        var level = Get(bank, "PetLevel");
        var levelMax = Get(bank, "PetLevelMax");
        cancellationToken.ThrowIfCancellationRequested();
        string opId;
        try { opId = Text(Call(bank, "PrepareLocalOrder", code, isBuy, price, qty), "OpId"); }
        catch (Exception ex)
        {
            var cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            if (pendingOrders.Count > previousCount)
                return UndoUnsentOrder(bank, receipt with { opId = Text(pendingOrders[previousCount], "OpId") }, cause.Message);
            return new(cause is InvalidOperationException ? ToolExecutionStatus.Rejected : ToolExecutionStatus.Failed,
                cause.Message, receipt with { accepted = false });
        }
        receipt = receipt with { opId = opId };
        string binding;
        try { binding = Call(bank, "EnsureBindingId")?.ToString() ?? ""; }
        catch (Exception ex) { return UndoUnsentOrder(bank, receipt, ex.Message); }
        if (cancellationToken.IsCancellationRequested)
            return UndoUnsentOrder(bank, receipt with { errorCode = "cancelled_before_dispatch" },
                "调用已取消，本单未提交。", ToolExecutionStatus.Rejected);

        try
        {
            // 请求发出后继续收取回执，避免调用取消把已提交委托误报为失败。
            var r = await InvokeAsync(client, "PlaceOrderAsync", opId, binding, code, isBuy, price, qty, level, levelMax);
            if (Get(r, "Ok") is not true)
            {
                var errorCode = Text(r, "Code");
                var message = ApiError(isBuy ? "买入失败" : "卖出失败", r);
                receipt = receipt with { errorCode = errorCode };
                if (IsTransportFailure(errorCode))
                    return new(ToolExecutionStatus.Unknown, $"服务器是否受理委托尚不明确。请先用 stock_sync 核对。{message}", receipt);
                return UndoUnsentOrder(bank, receipt, message, ToolExecutionStatus.Rejected);
            }

            receipt = receipt with { accepted = true, settlementPending = true };
            var server = Get(r, "Data");
            if (server is null || Get(server, "OrderId") is not long orderId || orderId <= 0)
                return new(ToolExecutionStatus.Partial, "服务器已受理，但回执缺少有效委托号。请用 stock_sync 核对。", receipt);
            receipt = receipt with { orderId = orderId, serverStatus = Get(server, "Status") as int?,
                filledQty = Get(server, "FilledQty") as int?, fillPrice = Round(Get(server, "FillPrice")) };
            if (Field(dlc, "ending") is true || !ReferenceEquals(Field(dlc, "travel"), service))
                return new(ToolExecutionStatus.Partial, "服务器已受理，旅行存档已切换。请在原存档用 stock_sync 核对。", receipt);
            Call(bank, "ConfirmOrderAccepted", opId, orderId);
        }
        catch (Exception ex)
        {
            if (receipt.accepted == true)
                return new(ToolExecutionStatus.Partial, $"服务器已受理，本地确认未完成。请用 stock_sync 核对。{ex.Message}", receipt);
            return new(ToolExecutionStatus.Unknown, $"服务器是否受理委托尚不明确。请先用 stock_sync 核对。{ex.Message}", receipt);
        }

        var text = JsonSerializer.Serialize(new
        {
            accepted = true,
            receipt.side, receipt.code, receipt.qty, receipt.price, receipt.opId, receipt.orderId,
            status = receipt.serverStatus, receipt.filledQty, receipt.fillPrice,
            next = "撮合为异步：稍后用 stock_sync 同步成交并更新持仓与账本。"
        }, Json);
        return new(ToolExecutionStatus.Succeeded, text, receipt);
    }

    private static TradeOutcome UndoUnsentOrder(object bank, TradeReceipt receipt, string message,
        ToolExecutionStatus status = ToolExecutionStatus.Failed)
    {
        receipt = receipt with { accepted = false };
        try
        {
            Call(bank, "RollbackLocalOrder", receipt.opId);
            return new(status, $"{message} 已撤销本地冻结。", receipt);
        }
        catch (Exception ex)
        {
            return new(ToolExecutionStatus.Partial, $"{message} 本地冻结状态仍需核对。{ex.Message}", receipt);
        }
    }

    /// <summary>同步成交：应用服务器增量交付，更新持仓/盈亏/账本。</summary>
    private async Task<ToolExecutionResult> StockSync(object dlc, object service, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Blocked("stock_sync") is { } blocked) return new(ToolExecutionStatus.Rejected, blocked);
        if (Field(dlc, "ending") is true || !ReferenceEquals(Field(dlc, "travel"), service))
            return new(ToolExecutionStatus.Rejected, "旅行存档已切换，同步尚未开始。");
        var bank = BankService(service);
        var client = BankClient(dlc);
        if (!CanAuth(client))
            return new(ToolExecutionStatus.Rejected, $"股市同步需要正式版 Steam 登录：{SafeAuthReason(client)}");
        var save = Get(bank, "Save")!;
        var binding = Text(save, "StockBindingId");
        if (binding.Length == 0) binding = Call(bank, "EnsureBindingId")?.ToString() ?? "";
        var seq = Get(save, "LastDeliverySeq");
        var level = Get(bank, "PetLevel");
        var levelMax = Get(bank, "PetLevelMax");
        var metrics = Call(bank, "CollectPendingMetricUploads");
        try
        {
            var r = await InvokeAsync(client, "SyncStockAsync", binding, seq, level, levelMax, metrics);
            if (Get(r, "Ok") is not true) return ApiFailure("同步成交失败", r, mutating: true);
            var sync = Get(r, "Data")!;
            if (Field(dlc, "ending") is true || !ReferenceEquals(Field(dlc, "travel"), service))
                return new(ToolExecutionStatus.Partial, "已收到服务器交付，旅行存档已切换。请在原存档重新同步。");

            if (metrics is ICollection { Count: > 0 }) Call(bank, "MarkMetricsUploaded", metrics);
            var beforeApply = Convert.ToInt64(Get(save, "LastDeliverySeq"));
            var applied = Call(bank, "ApplyStockSync", sync) is true;
            var mismatch = Get(bank, "StockSyncMismatch") is true;
            var boundState = Get(sync, "BoundState") as int?;
            var lastDeliverySeq = Convert.ToInt64(Get(save, "LastDeliverySeq"));
            var deliveryAdvanced = lastDeliverySeq > beforeApply;
            var status = mismatch ? (applied ? ToolExecutionStatus.Partial : ToolExecutionStatus.Rejected) :
                boundState == 1 ? ToolExecutionStatus.Succeeded : ToolExecutionStatus.Rejected;
            var note = mismatch ? "交付与本地委托或存档绑定不匹配。" : boundState != 1 ? "当前存档未绑定股市账户。" :
                deliveryAdvanced ? "成交已同步到本地持仓与账本。" :
                applied ? "已更新本地委托状态，本次没有新的成交交付。" : "同步检查完成，本次没有新的成交交付。";
            var text = JsonSerializer.Serialize(new { ok = applied, syncMismatch = mismatch, lastDeliverySeq, note }, Json);
            return new(status, text, new { applied, syncMismatch = mismatch, boundState, lastDeliverySeq, deliveryAdvanced, note });
        }
        catch (Exception ex)
        {
            return new(ToolExecutionStatus.Unknown, $"同步中断。请检查本地委托与持仓后再同步。{ex.Message}");
        }
    }

    private async Task<ToolExecutionResult> CancelOrder(object dlc, object service, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        var bank = BankService(service);
        var client = BankClient(dlc);
        if (!CanAuth(client))
            return new(ToolExecutionStatus.Rejected, $"撤单需要正式版 Steam 登录：{SafeAuthReason(client)}");
        var save = Get(bank, "Save")!;
        var binding = Text(save, "StockBindingId");
        var orderId = long.TryParse(args.GetValueOrDefault("orderId", ""), out var oid) ? oid : 0L;
        if (orderId <= 0) throw new ArgumentException("请用 orderId 指定服务器委托号（见 bank_status 的 pending）。");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var r = await InvokeAsync(client, "CancelOrderAsync", binding, orderId);
            if (Get(r, "Ok") is not true)
            {
                var failure = ApiFailure("撤单失败", r, mutating: true);
                return new(failure.Status, failure.Message, new { orderId, errorCode = Text(r, "Code") });
            }
            var d = Get(r, "Data")!;
            var filledQty = Tup(d, "Item2");
            var serverStatus = Tup(d, "Item3");
            var message = $"撤单已完成：委托 {Tup(d, "Item1")}，已成交 {filledQty}，状态 {serverStatus}。请用 stock_sync 同步最新持仓。";
            return new(ToolExecutionStatus.Succeeded, RenderBank(service, message), new { orderId, filledQty, serverStatus, settlementPending = true });
        }
        catch (Exception ex)
        {
            return new(ToolExecutionStatus.Unknown, $"撤单结果尚不明确。请先用 stock_sync 核对。{ex.Message}", new { orderId });
        }
    }

    // ── 辅助 ────────────────────────────────────────────────────────────

    private static double ChangePct(object quote)
    {
        var refPrice = Convert.ToDouble(Get(quote, "RefPrice") ?? 0d);
        var last = Convert.ToDouble(Get(quote, "LastTradePrice") ?? 0d);
        if (refPrice <= 0 || last <= 0) return 0;
        return Math.Round((last - refPrice) / refPrice * 100, 2);
    }

    /// <summary>反射调用返回 Task&lt;T&gt; 的实例方法并取 Result。参数按位置补齐默认值。</summary>
    private static async Task<object> InvokeAsync(object target, string method, params object?[] args)
    {
        var info = target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(target.GetType().Name, method);
        var parameters = info.GetParameters();
        var call = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
            call[i] = i < args.Length ? args[i] : (parameters[i].HasDefaultValue ? parameters[i].DefaultValue : null);
        var task = (Task)info.Invoke(target, call)!;
        await task.ConfigureAwait(true);
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static string ApiError(string prefix, object result)
    {
        var code = Text(result, "Code");
        var message = Text(result, "Message");
        return string.IsNullOrWhiteSpace(code) ? $"{prefix}：{message}" : $"{prefix}（{code}）：{message}";
    }

    private static bool IsTransportFailure(string code) => code is "" or "HttpError" or "NetworkError" or "InvalidResponse";

    private static ToolExecutionResult ApiFailure(string prefix, object result, bool mutating)
    {
        var errorCode = Text(result, "Code");
        var status = IsTransportFailure(errorCode) ? (mutating ? ToolExecutionStatus.Unknown : ToolExecutionStatus.Failed) :
            ToolExecutionStatus.Rejected;
        return new(status, ApiError(prefix, result), new { errorCode });
    }

    private static double ParseAmount(Dictionary<string, string> args, string key)
    {
        var raw = args.GetValueOrDefault(key, "");
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value) || Math.Round(value, 2, MidpointRounding.AwayFromZero) <= 0)
            throw new ArgumentException($"请用 {key} 指定正数金额。");
        return Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }

    private static double Round(object? value) =>
        value is null ? 0 : Math.Round(Convert.ToDouble(value), 2, MidpointRounding.AwayFromZero);

    private static double Round2(object? value) =>
        value is null ? 0 : Math.Round(Convert.ToDouble(value), 4, MidpointRounding.AwayFromZero);

    /// <summary>读取 ValueTuple 字段（Item1/Item2/…）：Get 只认属性，元组只有字段。</summary>
    private static object? Tup(object? tuple, string field) =>
        tuple is null ? null : tuple.GetType().GetField(field, BindingFlags.Instance | BindingFlags.Public)?.GetValue(tuple);

    /// <summary>把 object[] 重建成具体元素类型的 List&lt;T&gt;，供反射方法（如 IReadOnlyList&lt;StockQuoteItem&gt;）使用。</summary>
    private static object? TypedList(object?[] items, string elementTypeName)
    {
        var elementType = items.FirstOrDefault(i => i is not null)?.GetType()
            ?? AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType(elementTypeName))
                .FirstOrDefault(t => t is not null)
            ?? throw new InvalidOperationException($"未找到类型 {elementTypeName}，无法构造参数。");
        var listType = typeof(List<>).MakeGenericType(elementType);
        var list = (IList)Activator.CreateInstance(listType)!;
        foreach (var item in items) list.Add(item);
        return list;
    }

    private static string RenderBank(object service, string text)
    {
        try { return Render(service, text); }
        catch (Exception ex) when (ex is MissingMemberException or TargetInvocationException) { return text; }
    }
}
