using System.Collections;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using VPetLLM.Core.Abstractions.Models;

namespace TravelPetIntegration;

internal sealed partial class TravelSession
{
    private const string DlcAssembly = "VPet.TravelPet";
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Dictionary<string, OfferedChoice> _choices = new();

    /// <summary>用户开关；由插件初始化时注入，默认全开。</summary>
    public TravelSettings Settings { get; set; } = new();

    /// <summary>模型试图使用已关闭的能力时返回的原因；允许则返回 null。</summary>
    internal string? Blocked(string action) => action switch
    {
        "choose" or "skip" or "endings" or "badge" or "open_event" when !Settings.AutoChoose => "用户已在设置里关闭了 AI 自主选择，请先征求用户意见再行动。",
        "buy" or "buy_food" when !Settings.AllowBuy => "用户已在设置里关闭了 AI 购物，请让用户自己在旅行商店购买。",
        "start" or "return" or "pause" or "resume" when !Settings.AllowDrive => "用户已在设置里关闭了 AI 控制行程，请让用户自己操作。",
        "feed" or "use_item" or "voucher" when !Settings.AllowUseItem => "用户已在设置里关闭了 AI 使用道具，请让用户自己操作。",
        "open_map" or "open_shop" or "open_bag" or "open_story" when !Settings.AllowOpenWindow => "用户已在设置里关闭了 AI 打开窗口，请让用户自己打开。",
        "loan_apply_starter" or "loan_apply" or "loan_repay" or "deposit_demand" or "withdraw_demand" or "claim_interest" or "open_fixed" or "redeem_fixed" when !Settings.AllowBank => "用户已在设置里关闭了 AI 办理银行存贷，请让用户自己在银行窗口操作。",
        "buy_stock" or "sell_stock" or "place_limit_order" or "batch_trade" or "auto_watch" or "stock_sync" or "cancel_order" when !Settings.AllowStock => "用户已在设置里关闭了 AI 操作股市，请让用户自己在银行窗口交易。",
        "sell_item" when !Settings.AllowSell => "用户已在设置里关闭了 AI 卖回道具，请让用户自己处理背包。",
        _ => null
    };

    internal static bool IsReadOnlyAction(string action) => action is
        "status" or "map" or "plan" or "shop" or "food_shop" or "settlement" or "endings" or
        "bank_status" or "loan_preview" or "saving_preview" or "market_watch" or "stock_detail";

    public async Task<string> Execute(object window, Dictionary<string, string> args) =>
        (await ExecuteResult(window, args, CancellationToken.None, structured: false)).Message;

    internal async Task<ToolExecutionResult> ExecuteResult(object window, Dictionary<string, string> args,
        CancellationToken cancellationToken, bool structured)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var action = args.GetValueOrDefault("action");
        string[] allowed = action switch
        {
            "status" => ["action"],
            "pause" => ["action", "reason"],
            "resume" or "settlement" or "skip" or "acknowledge" or "endings" or "open_event" or "open_story" => ["action"],
            "open_map" or "open_shop" or "open_bag" => ["action"],
            "badge" => ["action", "ending"],
            "voucher" => ["action", "item", "vehicle"],
            "feed" => ["action", "food"],
            "use_item" => ["action", "item"],
            "return" => ["action", "reason"],
            "plan" => ["action", "destination", "vehicle", "planet", "region", "tools", "foods", "page"],
            "start" => ["action", "destination", "vehicle", "tools", "foods"],
            "map" => ["action", "planet", "region", "destination", "page"],
            "shop" => ["action", "item", "page"],
            "buy" => ["action", "item", "count", "budget"],
            "sell_item" => ["action", "item", "count"],
            "food_shop" => ["action", "item", "page"],
            "buy_food" => ["action", "item", "count", "budget"],
            "choose" => ["action", "choice"],
            "bank_status" => ["action"],
            "loan_preview" => ["action", "principal"],
            "loan_apply_starter" => ["action"],
            "loan_apply" => ["action", "principal", "guarantor", "opId", "addQuota"],
            "loan_repay" => ["action", "amount"],
            "saving_preview" => ["action"],
            "deposit_demand" => ["action", "amount"],
            "withdraw_demand" => ["action", "amount"],
            "claim_interest" => ["action"],
            "open_fixed" => ["action", "amount", "term"],
            "redeem_fixed" => ["action", "id"],
            "market_watch" => ["action", "code"],
            "stock_detail" => ["action", "code"],
            "buy_stock" => ["action", "code", "price", "qty"],
            "sell_stock" => ["action", "code", "price", "qty"],
            "place_limit_order" => ["action", "code", "side", "price", "qty", "tif", "expireDays"],
            "batch_trade" => ["action", "orders"],
            "auto_watch" => ["action", "code", "buyBelow", "sellAbove", "qty", "once"],
            "stock_sync" => ["action"],
            "cancel_order" => ["action", "orderId"],
            _ => throw new ArgumentException("未知旅行操作。")
        };
        if (args.Keys.Except(allowed).Any()) throw new ArgumentException("有不适用于当前操作的参数。");
        if (Blocked(action ?? "") is { } blocked) return new(ToolExecutionStatus.Rejected, blocked);

        var officialApi = FindOfficialApi(window);
        if (officialApi is not null &&
            await ExecuteOfficial(officialApi, action!, args, cancellationToken) is { } officialResult)
            return officialResult;

        var dlc = ((IEnumerable?)Get(window, "Plugins"))?.Cast<object>().FirstOrDefault(plugin =>
            plugin.GetType().FullName == "VPet.TravelPet.TravelPet" && plugin.GetType().Assembly.GetName().Name == DlcAssembly);
        if (dlc is null) return new(ToolExecutionStatus.Rejected, "当前桌宠未加载 TravelPet DLC。");

        var readOnly = IsReadOnlyAction(action!);
        if (!structured || !readOnly) Call(dlc, "EnsureCurrentSave");
        // 新版 DLC 已移除 loadError，旧版仍需返回实际的加载错误。
        if (dlc.GetType().GetField("loadError", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(dlc) is string error)
            return new(ToolExecutionStatus.Failed, error);
        if (Field(dlc, "ending") is true || Field(dlc, "travel") is not { } service)
            return new(ToolExecutionStatus.Failed, "TravelPet DLC 尚未就绪。");
        if (!structured || !readOnly) ReattachIfReplaced(service);
        cancellationToken.ThrowIfCancellationRequested();

        switch (action)
        {
            case "market_watch": return await MarketWatch(dlc, service, args, structured, cancellationToken);
            case "stock_detail": return await StockDetail(dlc, args, structured, cancellationToken);
            case "buy_stock": return (await Trade(dlc, service, args, isBuy: true, cancellationToken)).ToResult();
            case "sell_stock": return (await Trade(dlc, service, args, isBuy: false, cancellationToken)).ToResult();
            case "place_limit_order": return await PlaceLimitOrder(dlc, service, args, cancellationToken);
            case "batch_trade": return await BatchTrade(dlc, service, args, cancellationToken);
            case "auto_watch": return await AutoWatch(dlc, service, args, cancellationToken);
            case "stock_sync": return await StockSync(dlc, service, cancellationToken);
            case "cancel_order": return await CancelOrder(dlc, service, args, cancellationToken);
            case "settlement": return Settlement(service);
        }

        var text = action switch
        {
            "status" => Status(service),
            "map" => Map(service, args),
            "open_map" => OpenMap(dlc),
            "open_shop" => OpenShop(dlc),
            "open_bag" => OpenBag(dlc),
            "choose" => Choose(service, Required(args, "choice")),
            "pause" => Pause(service, args),
            "resume" => Resume(service),
            "feed" => Feed(service, Required(args, "food")),
            "use_item" => UseItem(service, Required(args, "item")),
            "return" => ReturnEarly(service, args),
            "skip" => SkipStory(service),
            "endings" => Endings(service),
            "badge" => Badge(service, Required(args, "ending")),
            "voucher" => Voucher(service, args),
            "acknowledge" => Acknowledge(service),
            "open_event" => OpenEvent(service),
            "open_story" => OpenStory(dlc),
            "plan" => Plan(window, service, args, officialApi),
            "shop" => Shop(service, args),
            "buy" => Buy(window, service, args),
            "sell_item" => SellItem(window, service, args),
            "food_shop" => FoodShop(window, service, args),
            "buy_food" => BuyFood(window, service, args),
            "start" => Start(window, service, args),
            "bank_status" => BankStatus(dlc, service),
            "loan_preview" => LoanPreview(service, args),
            "loan_apply_starter" => LoanApplyStarter(service),
            "loan_apply" => LoanApply(service, args),
            "loan_repay" => LoanRepay(service, args),
            "saving_preview" => SavingPreview(service),
            "deposit_demand" => DepositDemand(service, args),
            "withdraw_demand" => WithdrawDemand(service, args),
            "claim_interest" => ClaimInterest(service),
            "open_fixed" => OpenFixed(service, args),
            "redeem_fixed" => RedeemFixed(service, args),
            _ => throw new InvalidOperationException()
        };
        if (structured && readOnly) return new(ToolExecutionStatus.Succeeded, text, JsonSerializer.Deserialize<JsonElement>(text));
        return new(ToolExecutionStatus.Unknown, text);
    }

    /// <summary>系统提示用的动态摘要；只读，不触发 EnsureCurrentSave 以免在模型线程写档。</summary>
    internal string CurrentSummary
    {
        get
        {
            var service = _hookedService;
            if (service is null) return "";
            try
            {
                var state = Text(service, "State");
                if (state == "Idle") return "当前没有进行中的旅行。";
                var paused = Get(service, "IsPaused") is true ? "（已暂停）" : "";
                var pending = Pending(service, Get(service, "Trip")!, state, Get(service, "IsPaused") is true);
                return pending is null
                    ? $"旅行进行中{paused}，状态 {state}。"
                    : $"旅行{paused}等待选项：{Render(service, Text(pending.Definition, "Text"))}";
            }
            catch (Exception ex) when (ex is MissingMemberException or ArgumentException or TargetInvocationException)
            {
                return "";
            }
        }
    }

    internal void MarkHookFallback(string reason) => _hookNote = reason;
    private string _hookNote = "";

    private string Pause(object service, Dictionary<string, string> args)
    {
        if (Text(service, "State") == "Idle") return "当前没有进行中的旅行。";
        if (Get(service, "IsPaused") is true) return "旅行已经处于暂停状态。";
        Call(service, "Pause", args.GetValueOrDefault("reason", "手动暂停") is { Length: > 0 } r ? r : "手动暂停");
        return "旅行已暂停。";
    }

    private string Resume(object service)
    {
        if (Get(service, "IsPaused") is not true) return "旅行没有处于暂停状态。";
        Call(service, "Resume");
        return "旅行已继续。";
    }

    private string Feed(object service, string food)
    {
        return Call(service, "FeedFromBackpack", ResolveFood(service, food)) is true
            ? $"已从背包喂食 {food}。"
            : $"无法从背包喂食 {food}：请确认背包里有这份食物，且旅行允许进食。";
    }

    private string UseItem(object service, string item)
    {
        var id = ResolveItem(service, item);
        var reason = Call(service, "CanUseTripItem", id, null);
        if (reason is string blocked) return Render(service, blocked);
        var result = Call(service, "UseTripItem", id) as string;
        return result is null ? "道具未生效，请查询当前状态。" : Render(service, result);
    }

    private ToolExecutionResult Settlement(object service)
    {
        var trip = Get(service, "Trip");
        if (trip is null || Get(trip, "Result") is not { } result)
            return new(ToolExecutionStatus.Rejected, "当前没有可查看的结算。");
        var collections = (IList?)Get(result, "NewCollections") ?? new List<object>();
        var items = Counts(service, result, "ReturnedItems");
        var foods = Counts(service, result, "ReturnedFoods");
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            title = Render(service, Text(result, "Title")),
            earnedMoney = Get(trip, "EarnedMoney"),
            earnedExperience = Get(trip, "EarnedExperience"),
            newCollections = collections.Cast<object>().Select(id => Convert.ToString(id)),
            returnedItems = items, returnedFoods = foods,
            state = Text(service, "State"),
            next = Text(service, "State") == "Settlement" ? "看完后用 acknowledge 确认，桌宠会回到待机。" : null
        });
    }

    private static ToolExecutionResult JsonResult(ToolExecutionStatus status, object data)
    {
        var result = JsonSerializer.SerializeToElement(data, Json);
        return new(status, result.GetRawText(), result);
    }

    /// <summary>结算里回来的是 道具/食物 → 数量的字典，转成可读名称 + 数量。</summary>
    private static Dictionary<string, int> Counts(object service, object target, string name)
    {
        if (Get(target, name) is not IDictionary counts) return [];
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in counts)
        {
            var id = Convert.ToString(entry.Key) ?? "";
            var label = items[id] is { } item ? Render(service, Text(item, "Name")) : id;
            result[label] = Convert.ToInt32(entry.Value);
        }
        return result;
    }

    /// <summary>
    /// 剧情窗的“继续”推进：DLC 只在单选项且文字为“继续”时前进，遇到真实分支不会动。
    /// </summary>
    private string SkipStory(object service)
    {
        if (Text(service, "State") != "Story") return "当前不在剧情中。";
        var trip = Get(service, "Trip")!;
        var before = ((IList)Get(trip, "StoryHistory")!).Count;
        Call(service, "SkipStory");
        var after = ((IList)Get(trip, "StoryHistory")!).Count;
        if (after != before) return $"剧情已推进，新增 {after - before} 条记录。";
        return Text(service, "State") == "Settlement"
            ? "剧情已结束，请用 settlement 查看结算。"
            : "当前剧情需要做选择，无法直接继续。请用 status 查看选项。";
    }

    /// <summary>员工证可直达的成功结局清单；同时说明背包里还有几张。</summary>
    private string Endings(object service)
    {
        var endings = ((IEnumerable)Call(service, "AvailableSuccessEndings")!).Cast<object>().ToArray();
        var badges = BadgeItem(service) ?? [];
        return JsonSerializer.Serialize(new
        {
            state = Text(service, "State"),
            badges = badges.Select(id => new { id, name = Render(service, BadgeName(service, id)), owned = Call(service, "ItemCount", id) }),
            endings = endings.Select(ending => new { id = Text(ending, "Id"), name = Render(service, Text(ending, "Name")) }),
            next = endings.Length == 0
                ? "没有可用员工证直达的结局：需要在剧情中且背包里有员工证类道具，已通关的目的地不再提供。"
                : "用 badge 并填 endings 返回的 id 直达该结局。"
        }, Json);
    }

    private static string BadgeName(object service, string id)
    {
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        return items[id] is { } item ? Text(item, "Name") : id;
    }

    private string Badge(object service, string ending)
    {
        var endings = ((IEnumerable)Call(service, "AvailableSuccessEndings")!).Cast<object>().ToArray();
        var match = endings.FirstOrDefault(ending2 => Text(ending2, "Id") == ending ||
            Render(service, Text(ending2, "Name")).Contains(ending, StringComparison.OrdinalIgnoreCase));
        if (match is null) return "当前无法用员工证直达该结局。请先用 endings 查看可用结局。";
        Call(service, "UseStaffBadge", Text(match, "Id"));
        return $"已用员工证直达结局「{Render(service, Text(match, "Name"))}」。请用 settlement 查看结算。";
    }

    /// <summary>体验券：载具券要指定 vehicle，其余券一次发放整套高级用具。</summary>
    private string Voucher(object service, Dictionary<string, string> args)
    {
        if (Get(service, "DataEnabled") is not true) return "观光期间无法使用该道具。";
        var id = ResolveItem(service, Required(args, "item"));
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        if (items[id] is not { } item) return $"找不到道具 {id}。";
        var kind = Text(item, "TrialVoucherKind");
        if (kind.Length == 0) return $"{Render(service, Text(item, "Name"))} 不是体验券。";
        if (Call(service, "ItemCount", id) is not int count || count <= 0) return "仓库中没有该体验券。";
        var vehicle = args.GetValueOrDefault("vehicle", "");
        if (kind == "vehicle")
        {
            if (vehicle.Length == 0) return "这张是载具体验券，需要用 vehicle 指定要试用的载具 ID。";
            if (items[vehicle] is not { } vehicleItem || Text(vehicleItem, "EquipmentGroup") != "vehicle")
                return $"{vehicle} 不是载具。请用 shop 查询载具 ID。";
        }
        // DLC 返回的是发放道具的 id 列表；同时给出本地化名称，模型和玩家都能对上。
        var granted = ((IEnumerable)Call(service, "UseTrialVoucher", id, kind == "vehicle" ? vehicle : null)!)
            .Cast<string>().Select(grantedId => new
            {
                id = grantedId,
                name = items[grantedId] is { } grantedItem ? Render(service, Text(grantedItem, "Name")) : grantedId
            }).ToArray();
        return JsonSerializer.Serialize(new { used = Render(service, Text(item, "Name")), granted,
            next = "试用道具已进仓库，可按需装进背包后重新 plan。" }, Json);
    }

    /// <summary>结算窗口的“完成”：确认后 DLC 把行程置回待机。</summary>
    private string Acknowledge(object service)
    {
        if (Text(service, "State") != "Settlement") return "当前没有等待确认的结算。";
        Call(service, "AcknowledgeSettlement");
        return "已确认结算，桌宠回到待机状态。";
    }

    /// <summary>打开路遇界面会停掉倒计时（DLC 用 EventExpiresUtc=null 表示不再超时）。</summary>
    private string OpenEvent(object service)
    {
        var trip = Get(service, "Trip");
        if (trip is null) return "当前没有进行中的旅行。";
        var id = Text(trip, "ActiveEventId");
        if (id.Length == 0) return "当前没有进行中的路遇。";
        var expires = Get(trip, "EventExpiresUtc");
        Call(service, "OpenRoadEvent", id);
        var left = expires is DateTime deadline ? $"原本还剩 {(int)Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds)} 秒。" : "";
        return $"已暂停路遇倒计时，可以从容选择。{left}";
    }

    private static string OpenStory(object dlc)
    {
        Call(dlc, "OpenStory");
        return Field(dlc, "storyWindow") is null ? "DLC 未能打开剧情窗口，请检查当前游戏状态。" : "已打开 DLC 的剧情窗口。";
    }

    /// <summary>背包里可用于直达结局的道具（员工证类）。</summary>
    private static string[]? BadgeItem(object service)
    {
        var trip = Get(service, "Trip");
        if (trip is null) return null;
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        return ((IDictionary)Get(trip, "Backpack")!).Keys.Cast<string>()
            .Where(id => items[id] is { } item && Get(item, "CanSkipToSuccessEnding") is true).ToArray();
    }

    private string ReturnEarly(object service, Dictionary<string, string> args)
    {
        if (Text(service, "State") == "Idle") return "当前没有进行中的旅行。";
        Call(service, "ReturnEarly", args.GetValueOrDefault("reason") is { Length: > 0 } r ? r : null);
        return "已提前返回。请用 settlement 查看本次结算。";
    }

    private static string ResolveFood(object service, string name)
    {
        if (Call(service, "FoodCount", name) is int count && count > 0) return name;
        var byName = Values(Get(service, "Content")!, "Foods")
            .Select(food => Text(food, "Name"))
            .Where(n => n.Length > 0 && n.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return byName.Length == 1 ? byName[0] : name;
    }

    private static string ResolveItem(object service, string item)
    {
        var content = Get(service, "Content")!;
        if (Values(content, "Items").Any(i => Text(i, "Id") == item)) return item;
        var matches = Values(content, "Items").Where(i => Render(service, Text(i, "Name")).Contains(item, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? Text(matches[0], "Id") : item;
    }

    private string Status(object service)
    {
        var state = Text(service, "State");
        var trip = Get(service, "Trip");
        if (state == "Idle" || trip is null) return JsonSerializer.Serialize(new { state }, Json);

        var paused = Get(service, "IsPaused") is true;
        var pending = Pending(service, trip, state, paused);
        var options = pending is null ? [] : BuildOptions(service, trip, pending);
        return JsonSerializer.Serialize(new
        {
            state, paused, destination = Text(trip, "DestinationId"), vehicle = Text(trip, "VehicleId"),
            progress = Progress(service, trip),
            arrivalUtc = Get(trip, "ArrivalUtc"),
            nextEventSeconds = SecondsUntil(Get(trip, "NextEventUtc")),
            eventExpiresSeconds = TimeLeft(trip),
            speaker = pending is null || !pending.Story ? null : Render(service, Text(pending.Definition, "Speaker")),
            eventText = pending is null ? null : Render(service, Text(pending.Definition, "Text")),
            options,
            backpack = Names(service, trip),
            recentEvents = Recent(trip),
            actions = Hints(service, trip, state, paused, pending)
        }, Json);
    }

    /// <summary>行程进度（0–100）与剩余秒数；DLC 的 GetProgress 已经算好，避免重复推算时刻。</summary>
    private static object? Progress(object service, object trip)
    {
        if (Get(trip, "DepartureUtc") is not DateTime || Get(trip, "ArrivalUtc") is not DateTime) return null;
        if (Call(trip, "GetProgress", DateTime.UtcNow) is not ValueType progress) return null;
        // 返回值是 (RemainingSeconds, Fraction) 的 ValueTuple：两个成员是字段而非属性。
        if (progress.GetType().GetField("Item1")?.GetValue(progress) is not double remaining ||
            progress.GetType().GetField("Item2")?.GetValue(progress) is not double fraction) return null;
        return new { percent = Math.Round(fraction * 100, 1), remainingSeconds = (int)remaining };
    }

    private static int? SecondsUntil(object? utc) =>
        utc is DateTime deadline ? (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds) : null;

    /// <summary>背包里带出去的道具，转成名称 + 数量，模型据此决定要不要用。</summary>
    private static Dictionary<string, int> Names(object service, object trip)
    {
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in (IDictionary)Get(trip, "Backpack")!)
        {
            var id = Convert.ToString(entry.Key) ?? "";
            var count = Convert.ToInt32(entry.Value);
            if (count <= 0) continue;
            result[items[id] is { } item ? Render(service, Text(item, "Name")) : id] = count;
        }
        return result;
    }

    /// <summary>最近几条旅途见闻（超时、智能驾驶、道具损耗等），让模型知道刚才发生了什么。</summary>
    private static string[] Recent(object trip)
    {
        var log = (IEnumerable?)Get(trip, "EventLog");
        return log is null ? [] : log.Cast<object>().Select(Convert.ToString).Where(line => !string.IsNullOrWhiteSpace(line))
            .TakeLast(5).Cast<string>().ToArray();
    }

    /// <summary>
    /// 生成选项令牌。同一段待决内容的令牌保持不变，避免后续事件推送把已发给模型的令牌作废；
    /// 不属于当前待决内容的旧令牌一并清除。
    /// </summary>
    private List<object> BuildOptions(object service, object trip, PendingChoice pending)
    {
        foreach (var stale in _choices.Where(pair => !ReferenceEquals(pair.Value.Trip, trip) ||
                     pair.Value.Story != pending.Story || pair.Value.Id != pending.Id).Select(pair => pair.Key).ToArray())
            _choices.Remove(stale);

        var options = new List<object>();
        for (var index = 0; index < pending.Options.Count; index++)
        {
            var option = pending.Options[index]!;
            if (Call(service, "CanChoose", option) is not true) continue;
            var choice = _choices.FirstOrDefault(pair => pair.Value.Story == pending.Story && pair.Value.Id == pending.Id &&
                pair.Value.HistoryCount == pending.HistoryCount && pair.Value.Index == index &&
                ReferenceEquals(pair.Value.Option, option)).Key;
            if (choice is null)
            {
                choice = Guid.NewGuid().ToString("N");
                _choices.Add(choice, new OfferedChoice(trip, pending.Story, pending.Id, pending.HistoryCount, index, option));
            }
            options.Add(new { choice, text = Render(service, Text(option, "Text")) });
        }
        return options;
    }

    /// <summary>
    /// 事件推送负载：事件文字加上当前可选项令牌，模型收到事件即可直接 choose，
    /// 不必先额外调用一次 status。
    /// </summary>
    private const string ChoiceDecision = "请根据当前事件和用户偏好自主选择一项，用该项的 choice 原值提交一次。原生工具 travel_pet_choose 的参数为 {\"action\":\"choose\",\"choice\":\"所选令牌\"}；标记模式使用 <|plugin_travel_pet_begin|> action(choose), choice(所选令牌) <|plugin_travel_pet_end|>。用户要求手动选择时留给用户。";

    internal string EventPayload(object service, string kind, string text, object? detail)
    {
        var trip = Get(service, "Trip");
        var state = Text(service, "State");
        var paused = Get(service, "IsPaused") is true;
        var pending = trip is null ? null : Pending(service, trip, state, paused);
        List<object> options = [];
        if (Settings.AutoChoose && pending is not null)
        {
            options = BuildOptions(service, trip!, pending);
            if (string.IsNullOrWhiteSpace(text)) text = Render(service, Text(pending.Definition, "Text"));
        }
        return JsonSerializer.Serialize(new
        {
            @event = kind, text, detail, state, paused, options,
            decision = options.Count > 0 && kind is ("road_event" or "story_node")
                ? ChoiceDecision
                : null,
            timeLeftSeconds = TimeLeft(trip),
            actions = Hints(service, trip, state, paused, pending),
            utc = DateTime.UtcNow
        }, Json);
    }

    /// <summary>路遇剩余秒数；没有倒计时（已打开界面或没有路遇）时为 null。</summary>
    private static int? TimeLeft(object? trip) =>
        trip is not null && Get(trip, "EventExpiresUtc") is DateTime deadline
            ? (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds) : null;

    /// <summary>
    /// 当前状态下模型可以接着做哪些动作。事件推送带上它，模型就不必靠猜测决定下一步，
    /// 也不会在结算/暂停这类状态下乱调 choose。
    /// </summary>
    private static List<string> Hints(object service, object? trip, string state, bool paused, PendingChoice? pending)
    {
        if (trip is null || state == "Idle") return ["status", "map", "plan", "start"];
        if (state == "Settlement") return ["settlement", "acknowledge"];
        if (paused) return ["resume", "return", "status"];
        var hints = new List<string>();
        if (pending is not null)
        {
            hints.Add("choose");
            if (pending.Story && pending.Options.Count == 1 && Text(pending.Options[0], "Text") == "继续") hints.Add("skip");
            if (!pending.Story) hints.Add("open_event");
            if (pending.Story && BadgeItem(service) is { Length: > 0 }) { hints.Add("endings"); hints.Add("badge"); }
            if (pending.Story) hints.Add("open_story");
            return hints;
        }
        hints.Add("status");
        if (state == "Travelling") hints.AddRange(["pause", "use_item", "open_map", "open_bag", "open_shop", "return"]);
        else if (state == "Story") hints.AddRange(["skip", "open_story", "open_bag", "return"]);
        return hints;
    }

    private string Choose(object service, string token)
    {
        var trip = Get(service, "Trip");
        if (!_choices.Remove(token, out var choice) || !ReferenceEquals(trip, choice.Trip))
            return "选项已过期，请查询当前状态。";
        var pending = Pending(service, choice.Trip, Text(service, "State"), Get(service, "IsPaused") is true);
        if (pending is null || pending.Story != choice.Story || pending.Id != choice.Id ||
            pending.HistoryCount != choice.HistoryCount || choice.Index >= pending.Options.Count ||
            !ReferenceEquals(pending.Options[choice.Index], choice.Option) || Call(service, "CanChoose", choice.Option) is not true)
            return "当前事件或选项已变化，请查询当前状态。";

        _choices.Clear();
        if (!choice.Story)
        {
            var result = Call(service, "ChooseRoadEvent", choice.Id, choice.Index) as string;
            return result is null ? "路遇已结束或选项不可用，请查询当前状态。" : Render(service, result);
        }

        Call(service, "ChooseStory", choice.Id, choice.Index);
        var history = (IList)Get(choice.Trip, "StoryHistory")!;
        var applied = history.Cast<object>().Skip(choice.HistoryCount).Any(entry =>
            Text(entry, "Kind") == "Choice" && Text(entry, "NodeId") == choice.Id &&
            Get(entry, "ChoiceIndex") is int index && index == choice.Index);
        return applied ? "剧情选项已提交。请查询当前状态以查看下一段剧情。" : "剧情已变化，选项未提交。请查询当前状态。";
    }

    private static PendingChoice? Pending(object service, object trip, string state, bool paused)
    {
        var story = state == "Story";
        if (paused || (!story && state != "Travelling")) return null;
        var id = Text(trip, story ? "StoryNodeId" : "ActiveEventId");
        var data = (IDictionary)Get(Get(service, "Content")!, story ? "Story" : "Events")!;
        if (id.Length == 0 || data[id] is not { } definition) return null;
        return new PendingChoice(story, id, definition, (IList)Get(definition, "Choices")!,
            story ? ((IList)Get(trip, "StoryHistory")!).Count : 0);
    }

    private static string Plan(object window, object service, Dictionary<string, string> args, object? officialApi)
    {
        var tools = Supplies(args, "tools");
        var foods = Supplies(args, "foods");
        var vehicleFilter = args.GetValueOrDefault("vehicle", "");
        var content = Get(service, "Content")!;
        var vehicles = (IDictionary)Get(content, "Vehicles")!;
        var rows = new List<RouteCheck>();
        var stats = Readiness(service);
        foreach (var destination in Destinations(service, args))
        {
            var id = Text(destination, "Id");
            var enabled = Get(destination, "Enabled") is true;
            var required = Strings(destination, "RequiredItems").Select(item => Requirement(service, item, tools.GetValueOrDefault(item))).ToArray();
            var allowedVehicles = Strings(destination, "VehicleIds").ToArray();
            var candidateVehicles = vehicleFilter.Length == 0 ? allowedVehicles : [vehicleFilter];
            foreach (var vehicle in candidateVehicles.DefaultIfEmpty(""))
            {
                var details = vehicles[vehicle];
                var compatible = allowedVehicles.Contains(vehicle);
                var vehicleItem = details is null ? "" : Text(details, "RequiredItemId");
                var owned = details is not null && Call(service, "HasVehicle", details) is true;
                var officialEstimate = officialApi is not null && details is not null && compatible
                    ? CallOfficial(officialApi, "EstimateTrip", id, vehicle, tools, foods) : null;
                var reason = !enabled ? DisabledReason(destination) : vehicle.Length == 0 ? "此目的地暂无配置载具。" :
                    details is null ? "找不到该载具。" : !compatible ? "此载具无法抵达该地点。" :
                    officialEstimate is not null ? Get(officialEstimate, "CanStartReason") as string :
                    Call(service, "CanStart", id, vehicle, tools, foods) as string;
                rows.Add(new RouteCheck(id, Render(service, Text(destination, "Name")), vehicle,
                    details is null ? null : Render(service, Text(details, "Name")), owned,
                    vehicleItem.Length == 0 ? null : Requirement(service, vehicleItem, 0), required,
                    details is null || !compatible ? null : officialEstimate is null
                        ? Estimate(service, destination, details, tools, foods) : OfficialTripEstimate(officialEstimate),
                    reason is null ? null : Render(service, reason)));
            }
        }
        var checkedRoutes = Paginate(rows.OrderBy(row => row.reason is not null), args);
        var availableTools = Values(content, "Items").Where(item => Text(item, "Kind") == "Tool" && Text(item, "EquipmentGroup") != "vehicle")
            .Select(item => new { id = Text(item, "Id"), name = Render(service, Text(item, "Name")), count = Call(service, "ItemCount", Text(item, "Id")),
                weightKg = Get(item, "Weight"), equipmentGroup = Text(item, "EquipmentGroup"), capacityBonusKg = Get(item, "CapacityBonus"),
                effect = Render(service, Text(item, "EffectText")) })
            .Where(item => item.count is int count && count > 0);
        var availableFoods = ((IEnumerable)Get(window, "Items")!).Cast<object>().Select(item => Text(item, "Name"))
            .Where(name => name.Length > 0).Distinct().Select(name => new { name, count = Call(service, "FoodCount", name) })
            .Where(item => item.count is int count && count > 0).Select(item => FoodDetails(service, item.name, (int)item.count!));
        return JsonSerializer.Serialize(new { readiness = stats, tools, foods,
            routes = checkedRoutes.results.Where(row => row.reason is null), blocked = checkedRoutes.results.Where(row => row.reason is not null),
            checkedRoutes.page, checkedRoutes.total, checkedRoutes.nextPage,
            availableTools = Paginate(availableTools, args, 20), availableFoods = Paginate(availableFoods, args, 20) }, Json);
    }

    private static string Start(object window, object service, Dictionary<string, string> args)
    {
        var destination = Required(args, "destination");
        var vehicle = Required(args, "vehicle");
        var tools = Supplies(args, "tools");
        var foods = Supplies(args, "foods");
        if (Call(service, "CanStart", destination, vehicle, tools, foods) is string reason)
            return Render(service, reason);

        var save = window.GetType().GetMethod("Save", Type.EmptyTypes) ?? throw new MissingMethodException("宿主 Save() 不可用。");
        Call(service, "Start", destination, vehicle, tools, foods, null, null);
        save.Invoke(window, null);
        return $"DLC 已出发。目的地 {destination}，载具 {vehicle}。";
    }

    private static Dictionary<string, int> Supplies(Dictionary<string, string> args, string key)
    {
        var supplies = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!args.TryGetValue(key, out var text)) return supplies;
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException($"{key} 必须是 JSON 对象。");
        foreach (var item in document.RootElement.EnumerateObject())
        {
            if (item.Name.Length == 0 || item.Value.ValueKind != JsonValueKind.Number ||
                !item.Value.TryGetInt32(out var count) || count <= 0 || !supplies.TryAdd(item.Name, count))
                throw new ArgumentException($"{key} 的名称必须唯一，数量必须为正整数。");
        }
        return supplies;
    }

    private static string Required(Dictionary<string, string> args, string key) =>
        args.GetValueOrDefault(key) is { Length: > 0 } value ? value : throw new ArgumentException($"缺少 {key}。");

    private static IEnumerable<object> Values(object target, string name) => ((IDictionary)Get(target, name)!).Values.Cast<object>();
    private static string Render(object service, string text) => (string)Call(service, "ConvertText", text)!;
    private static string Text(object? target, string name) => target is null ? "" : Get(target, name)?.ToString() ?? "";

    private static object? Get(object target, string name) =>
        (target.GetType().GetProperty(name) ?? throw new MissingMemberException(target.GetType().Name, name)).GetValue(target);

    private static object? Field(object target, string name) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingFieldException(target.GetType().Name, name)).GetValue(target);

    private static object? Call(object target, string name, params object?[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.InvokeMethod, null, target, args);

    private sealed record PendingChoice(bool Story, string Id, object Definition, IList Options, int HistoryCount);
    private sealed record OfferedChoice(object Trip, bool Story, string Id, int HistoryCount, int Index, object Option);
}
