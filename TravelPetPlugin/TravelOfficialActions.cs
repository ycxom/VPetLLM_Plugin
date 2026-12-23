using System.Collections;
using VPetLLM.Core.Abstractions.Models;

namespace TravelPetIntegration;

internal sealed partial class TravelSession
{
    private readonly Dictionary<string, OfficialChoice> _officialChoices = new();

    private async Task<ToolExecutionResult?> ExecuteOfficial(object api, string action, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        // These operations depend on host inventory, controls or stock receipts absent from the public contract.
        if (action is "food_shop" or "buy_food" or "sell_item" or "open_event" or "buy_stock" or "sell_stock" or
            "place_limit_order" or "batch_trade" or "auto_watch" or "stock_sync" or "cancel_order" ||
            action == "return" && args.GetValueOrDefault("reason") is { Length: > 0 } ||
            action == "loan_apply" && HasGuarantee(args))
            return null;

        if (OfficialTravelContract(api).GetProperty("IsReady")!.GetValue(api) is not true)
            return new(ToolExecutionStatus.Failed, "TravelPet DLC 尚未就绪。");
        cancellationToken.ThrowIfCancellationRequested();

        if (action.StartsWith("open_", StringComparison.Ordinal) && action != "open_fixed")
        {
            var window = action switch
            {
                "open_map" => "Map", "open_shop" => "Shop", "open_bag" => "Bag", "open_story" => "Story",
                _ => throw new InvalidOperationException()
            };
            var method = OfficialTravelContract(api).GetMethod("OpenWindow")!;
            method.Invoke(api, [Enum.Parse(method.GetParameters()[0].ParameterType, window)]);
            return new(ToolExecutionStatus.Unknown, "已请求打开 DLC 窗口。");
        }

        switch (action)
        {
            case "status": return OfficialStatus(api);
            case "settlement": return OfficialSettlement(api);
            case "map": return OfficialMap(api, args);
            case "shop": return OfficialShop(api, args);
            case "buy": return OfficialBuy(api, args);
            case "endings": return OfficialEndings(api);
            case "choose":
                return OfficialChoose(api, Required(args, "choice"));
            case "badge":
                var ending = Required(args, "ending");
                var story = CallOfficial(api, "GetStoryState");
                var match = OfficialObjects(story, "AvailableSuccessEndings").FirstOrDefault(item =>
                    Text(item, "Id") == ending || Text(item, "Name").Contains(ending, StringComparison.OrdinalIgnoreCase));
                return match is null ? new(ToolExecutionStatus.Rejected, "当前无法用员工证直达该结局。请先用 endings 查看可用结局。") :
                    ApplyOfficialTravel(api, "UseStaffBadge", "已用员工证直达结局。请用 settlement 查看结算。", Text(match, "Id"));
            case "skip":
                var node = CallOfficial(api, "GetStoryState") is { } state ? Get(state, "StoryNode") : null;
                var choices = OfficialObjects(node, "Choices").ToArray();
                if (choices is not [var next] || Text(next, "Text") != "继续" || Get(next, "CanChoose") is not true)
                    return new(ToolExecutionStatus.Rejected, "当前没有可直接继续的剧情。请用 status 查看选项。");
                return ApplyOfficialTravel(api, "SkipStory", "剧情已推进，请查询当前状态。");
            case "start":
                var destination = Required(args, "destination");
                var vehicle = Required(args, "vehicle");
                return ApplyOfficialTravel(api, "StartTrip", $"DLC 已出发。目的地 {destination}，载具 {vehicle}。",
                    destination, vehicle, Supplies(args, "tools"), Supplies(args, "foods"), null);
            case "pause":
                return ApplyOfficialTravel(api, "PauseTrip", "旅行已暂停。",
                    args.GetValueOrDefault("reason") is { Length: > 0 } reason ? reason : "手动暂停");
            case "resume": return ApplyOfficialTravel(api, "ResumeTrip", "旅行已继续。");
            case "return": return ApplyOfficialTravel(api, "ReturnEarly", "已提前返回。请用 settlement 查看本次结算。");
            case "acknowledge": return ApplyOfficialTravel(api, "AcknowledgeSettlement", "已确认结算，桌宠回到待机状态。");
            case "feed":
                var food = Required(args, "food");
                var status = CallOfficial(api, "GetStatus");
                return ApplyOfficialTravel(api, "FeedFromBackpack", $"已从背包喂食 {food}。",
                    ResolveOfficialBagName(status, "BackpackFoods", food));
            case "use_item":
                var item = Required(args, "item");
                return ApplyOfficialTravel(api, "UseTripItem", "道具已使用。", ResolveOfficialItem(api, item));
            case "voucher":
                var voucher = Required(args, "item");
                return ApplyOfficialTravel(api, "UseTrialVoucher", "体验券已使用。",
                    ResolveOfficialItem(api, voucher), args.GetValueOrDefault("vehicle") is { Length: > 0 } target ? target : null);
            case "plan":
                return null; // Keep existing readiness and inventory details, and estimate each route through the API.
            default:
                return await ExecuteOfficialBank(api, action, args, cancellationToken);
        }
    }

    private static bool HasGuarantee(Dictionary<string, string> args) =>
        long.TryParse(args.GetValueOrDefault("guarantor"), out var guarantor) && guarantor != 0 ||
        args.GetValueOrDefault("opId") is { Length: > 0 } ||
        double.TryParse(args.GetValueOrDefault("addQuota"), out var quota) && quota != 0;

    private ToolExecutionResult ApplyOfficialTravel(object api, string method, string fallback, params object?[] args)
    {
        // Invalidate old option tokens before a call that may synchronously publish a fresh event.
        if (method is not ("ResumeTrip" or "UseTrialVoucher")) _officialChoices.Clear();
        return OfficialActionResult(CallOfficial(api, method, args), fallback);
    }

    private static ToolExecutionResult OfficialActionResult(object? result, string fallback)
    {
        if (result is null) return new(ToolExecutionStatus.Unknown, "DLC 未返回执行结果，请查询当前状态。");
        var message = Text(result, "Message");
        if (Get(result, "Ok") is true)
            return new(ToolExecutionStatus.Succeeded, string.IsNullOrWhiteSpace(message) ? fallback : message);
        var errorCode = Text(result, "Code");
        return new(ToolExecutionStatus.Rejected, string.IsNullOrWhiteSpace(message) ? "DLC 拒绝了该操作。" : message,
            new { errorCode });
    }

    private static IEnumerable<object> OfficialObjects(object? snapshot, string name) =>
        snapshot is not null && Get(snapshot, name) is IEnumerable list ? list.Cast<object>() : [];

    private static bool MatchesOfficial(object definition, string query) =>
        Text(definition, "Id").Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Text(definition, "Name").Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string ResolveOfficialBagName(object? status, string bag, string name)
    {
        if (status is null || Get(status, bag) is not IDictionary items || items.Contains(name)) return name;
        var matches = items.Keys.Cast<string>().Where(key => key.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches is [var match] ? match : name;
    }

    private static string ResolveOfficialItem(object api, string input)
    {
        var items = ((IEnumerable?)CallOfficial(api, "GetShopItems"))?.Cast<object>() ?? [];
        var matches = items.Where(item => MatchesOfficial(item, input)).ToArray();
        if (matches.Any(item => Text(item, "Id") == input)) return input;
        return matches is [var match] ? Text(match, "Id") : input;
    }

    private ToolExecutionResult OfficialStatus(object api)
    {
        if (CallOfficial(api, "GetStatus") is not { } status) return new(ToolExecutionStatus.Failed, "无法读取当前旅行状态。");
        var state = Text(status, "Phase");
        if (state == "Idle")
        {
            _officialChoices.Clear();
            return JsonResult(ToolExecutionStatus.Succeeded, new { state });
        }

        var paused = Get(status, "IsPaused") is true;
        var story = CallOfficial(api, "GetStoryState");
        var road = story is null ? null : Get(story, "RoadEvent");
        var node = story is null ? null : Get(story, "StoryNode");
        var options = paused ? EmptyOfficialOptions() : node is not null ? BuildOfficialOptions(api, status, node, story: true) :
            road is not null ? BuildOfficialRoadOptions(api, status, road) : EmptyOfficialOptions();
        var arrivalUtc = Get(status, "ArrivalUtc");
        var activeLog = ((IEnumerable?)CallOfficial(api, "GetTravelLogs"))?.Cast<object>().FirstOrDefault(log =>
            Text(log, "TripId") == Text(status, "TripId"));
        var hints = new List<string>();
        if (state == "Settlement") hints.AddRange(["settlement", "acknowledge"]);
        else if (paused) hints.AddRange(["resume", "return", "status"]);
        else if (node is not null)
        {
            if (options.Count > 0) hints.Add("choose");
            if (options.Count == 1 && OfficialObjects(node, "Choices").SingleOrDefault(choice => Get(choice, "CanChoose") is true) is { } option &&
                Text(option, "Text") == "继续") hints.Add("skip");
            if (Get(story!, "HasStaffBadge") is true) hints.AddRange(["endings", "badge"]);
            hints.Add("open_story");
        }
        else if (road is not null) hints.AddRange(["choose", "open_event"]);
        else hints.AddRange(["status", "pause", "use_item", "open_map", "open_bag", "open_shop", "return"]);
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            state, paused, destination = Text(status, "DestinationId"), vehicle = Text(status, "VehicleId"),
            progress = arrivalUtc is null ? null : new
            {
                percent = Math.Round(Convert.ToDouble(Get(status, "ProgressFraction")) * 100, 1),
                remainingSeconds = (int)Convert.ToDouble(Get(status, "RemainingSeconds"))
            },
            arrivalUtc, eventExpiresSeconds = SecondsUntil(Get(status, "RoadEventExpiresUtc")),
            speaker = paused || node is null ? null : Text(node, "Speaker"),
            eventText = paused || (node ?? road) is null ? null : Text(node ?? road, "Text"), options,
            backpack = Get(status, "BackpackTools"), backpackFoods = Get(status, "BackpackFoods"),
            recentEvents = OfficialObjects(activeLog, "Entries").TakeLast(5), actions = hints
        });
    }

    private List<object> EmptyOfficialOptions()
    {
        _officialChoices.Clear();
        return [];
    }

    private List<object> BuildOfficialRoadOptions(object api, object status, object road) =>
        BuildOfficialOptions(api, status, road, story: false);

    private List<object> BuildOfficialOptions(object api, object status, object definition, bool story)
    {
        var trip = Text(status, "TripId");
        if (trip.Length == 0 || Get(status, "IsPaused") is true) return EmptyOfficialOptions();
        var departure = Get(status, "DepartureUtc") as DateTime?;
        var id = Text(definition, "Id");
        var text = Text(definition, "Text");
        var current = OfficialObjects(definition, "Choices").Where(option => Get(option, "CanChoose") is true)
            .Select(option => new OfficialChoice(api, trip, departure, story, id, text,
                (int)Get(option, "Index")!, Text(option, "Text"), Get(option, "PreviouslyChosen") is true)).ToArray();
        foreach (var stale in _officialChoices.Where(pair => !current.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
            _officialChoices.Remove(stale);
        var options = new List<object>();
        foreach (var option in current)
        {
            var choice = _officialChoices.FirstOrDefault(pair => pair.Value == option).Key;
            if (choice is null)
            {
                choice = Guid.NewGuid().ToString("N");
                _officialChoices.Add(choice, option);
            }
            options.Add(new { choice, text = option.OptionText });
        }
        return options;
    }

    private ToolExecutionResult OfficialChoose(object api, string token)
    {
        if (!_officialChoices.Remove(token, out var choice) || !ReferenceEquals(api, choice.Api))
            return new(ToolExecutionStatus.Rejected, "选项已过期，请查询当前状态。");
        var status = CallOfficial(api, "GetStatus");
        var story = CallOfficial(api, "GetStoryState");
        var definition = story is null ? null : Get(story, choice.Story ? "StoryNode" : "RoadEvent");
        if (status is null || Text(status, "TripId") != choice.TripId || Get(status, "DepartureUtc") as DateTime? != choice.Departure ||
            Get(status, "IsPaused") is true || definition is null || Text(definition, "Id") != choice.Id ||
            Text(definition, "Text") != choice.DefinitionText || !OfficialObjects(definition, "Choices").Any(option =>
                Get(option, "Index") is int index && index == choice.Index && Get(option, "CanChoose") is true &&
                Text(option, "Text") == choice.OptionText && (Get(option, "PreviouslyChosen") is true) == choice.PreviouslyChosen))
            return new(ToolExecutionStatus.Rejected, "当前事件或选项已变化，请查询当前状态。");
        return ApplyOfficialTravel(api, choice.Story ? "ChooseStory" : "ChooseRoadEvent",
            "选项已提交。请查询当前状态。", choice.Id, choice.Index);
    }

    private sealed record OfficialChoice(object Api, string TripId, DateTime? Departure, bool Story, string Id,
        string DefinitionText, int Index, string OptionText, bool PreviouslyChosen);

    private static ToolExecutionResult OfficialSettlement(object api)
    {
        var story = CallOfficial(api, "GetStoryState");
        if (story is null || Get(story, "Settlement") is not { } settlement)
            return new(ToolExecutionStatus.Rejected, "当前没有可查看的结算。");
        var state = Text(story, "Phase");
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            title = Text(settlement, "Title"), earnedMoney = Get(settlement, "EarnedMoney"),
            earnedExperience = Get(settlement, "EarnedExperience"), newCollections = Get(settlement, "NewCollections"),
            returnedItems = Get(settlement, "ReturnedItems"), returnedFoods = Get(settlement, "ReturnedFoods"), state,
            next = state == "Settlement" ? "看完后用 acknowledge 确认，桌宠会回到待机。" : null
        });
    }

    private static ToolExecutionResult OfficialEndings(object api)
    {
        if (CallOfficial(api, "GetStoryState") is not { } story) return new(ToolExecutionStatus.Failed, "无法读取当前剧情状态。");
        var endings = OfficialObjects(story, "AvailableSuccessEndings")
            .Select(ending => new { id = Text(ending, "Id"), name = Text(ending, "Name") }).ToArray();
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            state = Text(story, "Phase"), hasStaffBadge = Get(story, "HasStaffBadge"), endings,
            next = endings.Length == 0 ? "当前没有可用员工证直达的结局。" : "用 badge 并填 endings 返回的 id 直达该结局。"
        });
    }

    private static ToolExecutionResult OfficialMap(object api, Dictionary<string, string> args)
    {
        if (CallOfficial(api, "GetCatalog") is not { } catalog) return new(ToolExecutionStatus.Failed, "旅行目录尚未就绪。");
        var planetFilter = args.GetValueOrDefault("planet", "");
        var regionFilter = args.GetValueOrDefault("region", "");
        var destinationFilter = args.GetValueOrDefault("destination", "");
        var planets = OfficialObjects(catalog, "Planets").Where(planet => MatchesOfficial(planet, planetFilter))
            .Select(planet => new { id = Text(planet, "Id"), name = Text(planet, "Name"), description = Text(planet, "Description") }).ToArray();
        var regions = OfficialObjects(catalog, "Regions").Where(region => MatchesOfficial(region, regionFilter))
            .Select(region => new { id = Text(region, "Id"), planet = Text(region, "PlanetId"),
                name = Text(region, "Name"), description = Text(region, "Description") }).ToArray();
        var destinations = OfficialObjects(catalog, "Destinations").Where(destination => MatchesOfficial(destination, destinationFilter) &&
            (planetFilter.Length == 0 || planets.Any(planet => planet.id == Text(destination, "PlanetId"))) &&
            (regionFilter.Length == 0 || regions.Any(region => region.planet == Text(destination, "PlanetId") && region.id == Text(destination, "RegionId"))))
            .Select(destination => new
            {
                id = Text(destination, "Id"), name = Text(destination, "Name"), planet = Text(destination, "PlanetId"), region = Text(destination, "RegionId"),
                open = Get(destination, "Enabled") is true, reason = Get(destination, "Enabled") is true ? null : DisabledReason(destination),
                visited = Get(destination, "Visited"), vehicles = Get(destination, "VehicleIds"), requiredItems = Get(destination, "RequiredItems")
            });
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            planets, regions = Paginate(regions.Where(region => planets.Any(planet => planet.id == region.planet)), args),
            destinations = Paginate(destinations, args)
        });
    }

    private static object OfficialTripEstimate(object estimate) => new
    {
        durationSeconds = Get(estimate, "DurationSeconds"), weightKg = Get(estimate, "BackpackWeight"),
        capacityKg = Get(estimate, "BackpackCapacity"), foodHours = Get(estimate, "EstimatedFoodHours"), drinkHours = Get(estimate, "EstimatedDrinkHours")
    };

    private static ToolExecutionResult OfficialShop(object api, Dictionary<string, string> args)
    {
        var status = CallOfficial(api, "GetStatus");
        var account = OfficialBankAccount(api);
        var balance = account is null ? (double?)null : Convert.ToDouble(Get(account, "AvailableMoney"));
        var dataEnabled = OfficialTravelContract(api).GetProperty("DataEnabled")!.GetValue(api) is true;
        var completedTrips = status is null ? 0 : Convert.ToInt32(Get(status, "CompletedTrips"));
        var query = args.GetValueOrDefault("item", "");
        var catalog = (((IEnumerable?)CallOfficial(api, "GetShopItems"))?.Cast<object>() ?? [])
            .Where(item => MatchesOfficial(item, query)).Select(item =>
            {
                var price = Convert.ToDouble(Get(item, "Price"));
                var unlockTrips = Convert.ToInt32(Get(item, "UnlockTrips"));
                var reason = !dataEnabled ? "观光时商店暂不营业。" : Get(item, "IsLocked") is true
                    ? completedTrips < unlockTrips ? $"需要完成 {unlockTrips} 趟旅行后解锁。" : "请先解锁该物品。"
                    : balance < price ? "金钱不足。" : null;
                return new { id = Text(item, "Id"), name = Text(item, "Name"), category = Text(item, "Category"), price,
                    owned = Get(item, "OwnedCount"), unlockTrips, explanation = Text(item, "EffectText"), canBuy = reason is null, reason };
            });
        return JsonResult(ToolExecutionStatus.Succeeded, new { balance, dataEnabled, completedTrips, catalog = Paginate(catalog, args) });
    }

    private static ToolExecutionResult OfficialBuy(object api, Dictionary<string, string> args)
    {
        var id = Required(args, "item");
        var count = PositiveInt(Required(args, "count"), "count");
        var budget = Budget(args);
        var item = ((IEnumerable?)CallOfficial(api, "GetShopItems"))?.Cast<object>().FirstOrDefault(item => Text(item, "Id") == id);
        if (item is null || Convert.ToDouble(Get(item, "Price")) <= 0)
            return new(ToolExecutionStatus.Rejected, "该物品未在旅行商店出售，请先查询 shop。");
        var cost = Convert.ToDouble(Get(item, "Price")) * count;
        if (!double.IsFinite(cost) || cost > budget) return new(ToolExecutionStatus.Rejected, "本次购买超过指定预算。");
        if (count > int.MaxValue - Convert.ToInt32(Get(item, "OwnedCount")))
            return new(ToolExecutionStatus.Rejected, "购买后库存数量超出范围。");
        var result = OfficialActionResult(CallOfficial(api, "PurchaseShopItem", id, count), "旅行商店购买成功。");
        return result.Status == ToolExecutionStatus.Succeeded ? JsonResult(result.Status, new
        {
            purchased = id, count, cost, message = result.Message, next = "重新调用 plan 检查购入物品、背包配置和出发条件。"
        }) : result;
    }

    private static (object Bank, Type Contract)? OfficialBank(object api)
    {
        var property = OfficialTravelContract(api).GetProperty("Bank");
        return property?.GetValue(api) is { } bank ? (bank, property.PropertyType) : null;
    }

    private static object? OfficialBankAccount(object api) => OfficialBank(api) is { } bank
        ? bank.Contract.GetMethod("GetAccount")!.Invoke(bank.Bank, null) : null;

    private static async Task<ToolExecutionResult?> ExecuteOfficialBank(object api, string action, Dictionary<string, string> args,
        CancellationToken cancellationToken)
    {
        if (OfficialBank(api) is not { } bank) return null;
        object? Invoke(string method, params object?[] parameters) => bank.Contract.GetMethod(method)!.Invoke(bank.Bank, parameters);

        switch (action)
        {
            case "bank_status":
            case "loan_preview":
            case "saving_preview":
                if (Invoke("GetAccount") is not { } account) return new(ToolExecutionStatus.Failed, "银行账户尚未就绪。");
                var hasActiveLoan = Get(account, "HasActiveLoan") is true;
                var principal = Round(Get(account, "LoanPrincipal"));
                var personalQuota = Round(Get(account, "PersonalLoanQuota"));
                var starterAvailable = Get(account, "CanApplyStarterLoan") is true;
                if (action == "loan_preview")
                {
                    var starter = starterAvailable ? Invoke("PreviewStarterLoan") : null;
                    var normal = double.TryParse(args.GetValueOrDefault("principal"), out var amount) &&
                        double.IsFinite(amount) && amount > 0 ? Invoke("PreviewNormalLoan", amount) : null;
                    var status = CallOfficial(api, "GetStatus");
                    return JsonResult(ToolExecutionStatus.Succeeded, new
                    {
                        hasActiveLoan, principal, personalQuota, starterAvailable,
                        starter = OfficialLoanOffer(starter), normal = OfficialLoanOffer(normal), travelState = Text(status, "Phase"),
                        note = hasActiveLoan ? "有未结清贷款时不能存款或买股；请先还清。" : "贷款无利息成本，只需归还本金；随贷物资免费赠送。"
                    });
                }

                var savings = OfficialSavings(account);
                if (action == "saving_preview") return JsonResult(ToolExecutionStatus.Succeeded, savings);

                return JsonResult(ToolExecutionStatus.Succeeded, new
                {
                    dataEnabled = Get(account, "DataEnabled"), money = Round(Get(account, "AvailableMoney")),
                    loans = new { hasActiveLoan, principal, personalQuota, starterAvailable,
                        totalRepaid = Round(Get(account, "LoanTotalRepaid")), reserveLine = Round(Get(account, "LoanReserveLine")) }, savings,
                    stock = new
                    {
                        needAuth = Get(account, "CanAuthenticateStock") is not true, authReason = Text(account, "StockAuthReason"),
                        localMode = Get(account, "IsLocalStockMode"), tradeQuota = Round(Get(account, "StockTradeQuota")),
                        todayProfit = Round(Get(account, "TodayProfit")), monthProfit = Round(Get(account, "MonthProfit")),
                        holdings = OfficialObjects(account, "Holdings").Select(holding => new
                        {
                            code = Text(holding, "CompanyCode"), shares = Convert.ToInt32(Get(holding, "Shares")) + Convert.ToInt32(Get(holding, "FrozenShares")),
                            frozenShares = Get(holding, "FrozenShares"), avgCost = Round(Get(holding, "AverageBuyPrice"))
                        }),
                        pending = OfficialObjects(account, "PendingOrders").Select(order => new
                        {
                            opId = Text(order, "OpId"), orderId = Get(order, "ServerOrderId"), code = Text(order, "CompanyCode"),
                            isBuy = Get(order, "IsBuy"), limitPrice = Get(order, "LimitPrice"), qty = Get(order, "Qty"),
                            filledQty = Get(order, "FilledQty"), frozenMoney = Get(order, "FrozenMoney"), localOnly = Get(order, "IsLocalOnly")
                        })
                    }
                });
            case "stock_detail":
                var code = Required(args, "code");
                if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("请用 code 指定股票代码。");
                var detail = await OfficialTaskResult((Task)Invoke("GetStockDetailAsync", code, cancellationToken)!);
                if (detail is null) return new(ToolExecutionStatus.Failed, "拉取股票详情失败。");
                return JsonResult(ToolExecutionStatus.Succeeded, new
                {
                    code, days = OfficialObjects(detail, "Days").TakeLast(14).Select(day => new
                    {
                        date = Text(day, "StatDate"), value = Round(Get(day, "Value")), changePct = Round(Get(day, "ChangePct")),
                        accounts = Get(day, "Accounts"), text = Text(day, "SummaryText")
                    }),
                    points = OfficialObjects(detail, "IntradayPoints").TakeLast(30).Select(point => new
                    {
                        atUtc = Get(point, "BucketUtc"), price = Round(Get(point, "Price")), refPrice = Round(Get(point, "RefPrice")),
                        volume = Get(point, "Volume")
                    })
                });
            case "market_watch":
                var market = await OfficialTaskResult((Task)Invoke("GetMarketAsync", cancellationToken)!);
                if (market is null) return new(ToolExecutionStatus.Failed, "拉取行情失败。");
                return OfficialMarket(market, Invoke("GetAccount"), args.GetValueOrDefault("code", ""));
            case "loan_apply_starter": return OfficialActionResult(Invoke("ApplyStarterLoan"), "已办理首航周转金。");
            case "loan_apply": return OfficialActionResult(Invoke("ApplyNormalLoan", ParseAmount(args, "principal")), "已办理个人额度贷款。");
            case "loan_repay": return OfficialActionResult(Invoke("RepayLoan", ParseAmount(args, "amount")), "已还款，请用 bank_status 查看余额。");
            case "deposit_demand": return OfficialActionResult(Invoke("DepositDemand", ParseAmount(args, "amount")), "已存入活期。");
            case "withdraw_demand": return OfficialActionResult(Invoke("WithdrawDemand", ParseAmount(args, "amount")), "已从活期取出。");
            case "claim_interest": return OfficialActionResult(Invoke("ClaimDemandInterest"), "已领取活期利息。");
            case "open_fixed":
                var term = int.TryParse(args.GetValueOrDefault("term"), out var days) ? days : 0;
                if (term <= 0) throw new ArgumentException("请用 term 指定定期期限（天），可用值见 saving_preview 的 fixedTerms。");
                return OfficialActionResult(Invoke("OpenFixedDeposit", ParseAmount(args, "amount"), term), "已开定期，请用 saving_preview 查看存单。");
            case "redeem_fixed":
                var id = Required(args, "id");
                if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("请用 id 指定要支取的定期单号（见 saving_preview）。");
                return OfficialActionResult(Invoke("RedeemFixedDeposit", id), "已支取定期。");
            default: return null;
        }
    }

    private static async Task<object?> OfficialTaskResult(Task task)
    {
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }

    private static object? OfficialLoanOffer(object? offer) => offer is null ? null : new
    {
        principal = Round(Get(offer, "Principal")), oldDebtSubsidy = Round(Get(offer, "OldDebtSubsidy")),
        supplyCost = Round(Get(offer, "SupplyCost")), netCash = Round(Get(offer, "NetCash")), balanceAfter = Round(Get(offer, "BalanceAfter"))
    };

    private static object OfficialSavings(object account) => new
    {
        totalPrincipal = Round(Get(account, "TotalSavingsPrincipal")), limit = Round(Get(account, "TotalSavingsLimit")),
        demandPrincipal = Round(Get(account, "DemandPrincipal")), demandClaimable = Round(Get(account, "DemandPreviewInterest")),
        hasActiveLoan = Get(account, "HasActiveLoan"),
        fixedTerms = new[] { 1, 3, 7, 14 }.Select(days => new { termDays = days, label = $"{days} 天定期" }),
        deposits = OfficialObjects(account, "Deposits").Select(deposit => new
        {
            id = Text(deposit, "Id"), principal = Round(Get(deposit, "Principal")), termDays = Get(deposit, "TermDays"),
            matured = Get(deposit, "Matured"), onlineRatePerDay = Get(deposit, "OnlineRate"), offlineRatePerDay = Get(deposit, "OfflineRate"),
            preview = new { remainingSeconds = Round2(Get(deposit, "RemainingSeconds")), previewInterest = Round(Get(deposit, "PreviewInterest")),
                maturedNow = Get(deposit, "Matured") }
        }),
        note = Get(account, "HasActiveLoan") is true ? "有未结清贷款时不能存款或开定期。" : "活期在线 0.2%/天、离线 0.02%/天；定期越长收益越高。"
    };

    private static ToolExecutionResult OfficialMarket(object market, object? account, string filter)
    {
        var stocks = OfficialObjects(market, "Stocks").Where(stock => Text(stock, "Code").Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            Text(stock, "Name").Contains(filter, StringComparison.OrdinalIgnoreCase)).Select(stock => new
        {
            code = Text(stock, "Code"), name = Text(stock, "Name"), refPrice = Round(Get(stock, "RefPrice")),
            prevRef = Round(Get(stock, "PrevRefPrice")), last = Round(Get(stock, "LastTradePrice")),
            changePct = Round(Get(stock, "ChangePct")), npcDir = Get(stock, "NpcDirection"), band = Get(stock, "BandLimit")
        });
        var recentTrades = OfficialObjects(market, "RecentTrades").TakeLast(10).Select(trade => new
        {
            code = Text(trade, "CompanyCode"), isBuy = Get(trade, "IsBuy"), price = Round(Get(trade, "Price")),
            qty = Get(trade, "Qty"), trader = Text(trade, "TraderName"), atUtc = Get(trade, "MatchedUtc")
        });
        return JsonResult(ToolExecutionStatus.Succeeded, new
        {
            nextMatchUtc = Get(market, "NextMatchUtc"), tradeQuota = account is null ? null : Get(account, "StockTradeQuota"),
            stocks, recentTrades, needAuth = account is null || Get(account, "CanAuthenticateStock") is not true,
            note = "下单需正式版 Steam 鉴权；price 参考 refPrice，qty 为股数。"
        });
    }
}
