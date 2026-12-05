using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace TravelPetIntegration;

internal sealed partial class TravelSession
{
    private static string Map(object service, Dictionary<string, string> args)
    {
        var content = Get(service, "Content")!;
        var planets = ((IEnumerable)Get(content, "Planets")!).Cast<object>()
            .Where(planet => Matches(service, planet, args.GetValueOrDefault("planet", "")))
            .Select(planet => new { id = Text(planet, "Id"), name = Render(service, Text(planet, "Name")),
                description = Render(service, Text(planet, "Description")) }).ToArray();
        var allRegions = ((IEnumerable)Get(content, "Regions")!).Cast<object>().ToArray();
        var regions = allRegions.Where(region => planets.Any(planet => planet.id == Text(region, "PlanetId")) &&
                Matches(service, region, args.GetValueOrDefault("region", "")))
            .Select(region => new { id = Text(region, "Id"), planet = Text(region, "PlanetId"),
                name = Render(service, Text(region, "Name")), description = Render(service, Text(region, "Description")) });
        var completed = Strings(Get(service, "SaveData")!, "CompletedDestinations").ToHashSet();
        var destinations = Destinations(service, args).Select(destination => new
        {
            id = Text(destination, "Id"), name = Render(service, Text(destination, "Name")),
            planet = Text(destination, "PlanetId"), region = Text(destination, "RegionId"),
            open = Get(destination, "Enabled") is true,
            reason = Get(destination, "Enabled") is true ? null : Render(service, DisabledReason(destination)),
            visited = completed.Contains(Text(destination, "Id")),
            vehicles = Strings(destination, "VehicleIds"), requiredItems = Strings(destination, "RequiredItems")
        });
        return JsonSerializer.Serialize(new { planets, regions = Paginate(regions, args), destinations = Paginate(destinations, args) }, Json);
    }

    private static string OpenMap(object dlc)
    {
        Call(dlc, "OpenMap");
        return Field(dlc, "window") is null ? "DLC 未能打开地图，请检查当前游戏状态。" : "已打开 DLC 的旅行地图。";
    }

    private static string OpenShop(object dlc)
    {
        Call(dlc, "OpenShop");
        return Field(dlc, "shopWindow") is null ? "DLC 未能打开商店，请检查当前游戏状态。" : "已打开 DLC 的旅行商店。";
    }

    private static string OpenBag(object dlc)
    {
        Call(dlc, "OpenBag");
        return Field(dlc, "bagWindow") is null ? "DLC 未能打开背包，请确认旅行正在进行。" : "已打开 DLC 的旅行背包。";
    }

    private static IEnumerable<object> Destinations(object service, Dictionary<string, string> args)
    {
        var content = Get(service, "Content")!;
        var planetFilter = args.GetValueOrDefault("planet", "");
        var regionFilter = args.GetValueOrDefault("region", "");
        var destinationFilter = args.GetValueOrDefault("destination", "");
        var planets = ((IEnumerable)Get(content, "Planets")!).Cast<object>()
            .Where(planet => Matches(service, planet, planetFilter)).Select(planet => Text(planet, "Id")).ToHashSet();
        var regions = ((IEnumerable)Get(content, "Regions")!).Cast<object>().Where(region => Matches(service, region, regionFilter))
            .Select(region => (Text(region, "PlanetId"), Text(region, "Id"))).ToHashSet();
        return Values(content, "Destinations").Where(destination =>
            (planetFilter.Length == 0 || planets.Contains(Text(destination, "PlanetId"))) &&
            (regionFilter.Length == 0 || regions.Contains((Text(destination, "PlanetId"), Text(destination, "RegionId")))) &&
            Matches(service, destination, destinationFilter));
    }

    private static string DisabledReason(object destination) =>
        Text(destination, "DisabledReason") is { Length: > 0 } reason ? reason : "这个目的地暂未开放。";

    private static object Readiness(object service)
    {
        var host = Field(service, "host")!;
        var pet = HostValue(host, "Pet")!;
        var rules = Get(Get(service, "Content")!, "Rules")!;
        return new
        {
            state = Text(service, "State"), travelConflict = HostValue(host, "TravelConflict"), dataEnabled = Get(service, "DataEnabled"),
            strength = Get(pet, "Strength"), food = Get(pet, "StrengthFood"), drink = Get(pet, "StrengthDrink"), health = Get(pet, "Health"),
            thresholds = new { strength = Get(rules, "ReturnStrengthBelow"), food = Get(rules, "ReturnFoodBelow"),
                drink = Get(rules, "ReturnDrinkBelow"), health = Get(rules, "ReturnHealthBelow") },
            mustRecover = Call(service, "MustReturn"), money = Get(pet, "Money")
        };
    }

    private static object? HostValue(object host, string property) => host.GetType()
        .GetInterface("VPet.TravelPet.Services.ITravelHost")!.GetProperty(property)!.GetValue(host);

    private static ItemRequirement Requirement(object service, string id, int packed)
    {
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        if (items[id] is not { } item) return new ItemRequirement(id, id, 0, packed, false, null, null);
        return new ItemRequirement(id, Render(service, Text(item, "Name")), Call(service, "ItemCount", id), packed,
            Get(item, "ForSale") is true && (double)Get(item, "Price")! > 0, ShopBlock(service, item), Get(item, "Price"));
    }

    private static object Estimate(object service, object destination, object vehicle, Dictionary<string, int> tools, Dictionary<string, int> foods)
    {
        var (foodHours, drinkHours) = (ValueTuple<double, double>)Call(service, "EstimateFoodEnduranceHours", vehicle, tools, foods)!;
        return new { durationSeconds = Call(service, "Duration", destination, vehicle, tools),
            weightKg = Call(service, "BackpackWeight", tools, foods), capacityKg = Call(service, "BackpackCapacity", vehicle, tools), foodHours, drinkHours };
    }

    private static object FoodDetails(object service, string name, int count)
    {
        var food = Call(service, "FindFood", name);
        return new { name, displayName = Call(service, "FoodDisplayName", name), count, weightKg = Call(service, "FoodWeight", name),
            food = food is null ? null : Get(food, "StrengthFood"), drink = food is null ? null : Get(food, "StrengthDrink") };
    }

    private static string Shop(object service, Dictionary<string, string> args)
    {
        var balance = (double)Get(HostValue(Field(service, "host")!, "Pet")!, "Money")!;
        var items = Values(Get(service, "Content")!, "Items").Where(item => Get(item, "ForSale") is true &&
            (double)Get(item, "Price")! > 0 && Matches(service, item, args.GetValueOrDefault("item", "")));
        return JsonSerializer.Serialize(new { balance, dataEnabled = Get(service, "DataEnabled"),
            completedTrips = Get(Get(service, "SaveData")!, "CompletedTrips"), catalog = Paginate(items.Select(item =>
            {
                var id = Text(item, "Id");
                var price = (double)Get(item, "Price")!;
                var reason = ShopBlock(service, item);
                return new { id, name = Render(service, Text(item, "Name")), kind = Text(item, "Kind"),
                    category = Render(service, Text(item, "EffectiveShopCategory")), price, owned = Call(service, "ItemCount", id),
                    unlockTrips = Get(item, "UnlockTrips"), requiresUnlock = Get(item, "RequiresUnlock"),
                    explanation = Render(service, Text(item, "EffectText")), canBuy = reason is null && balance >= price,
                    reason = reason ?? (balance < price ? "金钱不足。" : null) };
            }), args) }, Json);
    }

    private static string? ShopBlock(object service, object item)
    {
        if (Get(service, "DataEnabled") is not true) return "观光时商店暂不营业。";
        if (Call(service, "IsShopItemLocked", item) is not true) return null;
        var trips = (int)Get(item, "UnlockTrips")!;
        return trips > (int)Get(Get(service, "SaveData")!, "CompletedTrips")! ? $"需要完成 {trips} 趟旅行后解锁。" : "请先解锁该物品。";
    }

    private static string Buy(object window, object service, Dictionary<string, string> args)
    {
        var id = Required(args, "item");
        var count = PositiveInt(Required(args, "count"), "count");
        var budget = Budget(args);
        var items = (IDictionary)Get(Get(service, "Content")!, "Items")!;
        if (items[id] is not { } item || Get(item, "ForSale") is not true || (double)Get(item, "Price")! <= 0)
            return "该物品未在旅行商店出售，请先查询 shop。";
        var cost = (double)Get(item, "Price")! * count;
        if (!double.IsFinite(cost) || cost > budget) return "本次购买超过指定预算。";
        if (ShopBlock(service, item) is { } reason) return reason;
        var owned = (int)Call(service, "ItemCount", id)!;
        if (count > int.MaxValue - owned) return "购买后库存数量超出范围。";
        var save = window.GetType().GetMethod("Save", Type.EmptyTypes) ?? throw new MissingMethodException("宿主 Save() 不可用。");
        Call(service, "Purchase", id, count);
        save.Invoke(window, null);
        var balance = Get(HostValue(Field(service, "host")!, "Pet")!, "Money");
        return JsonSerializer.Serialize(new { purchased = id, count, cost, balance, owned = Call(service, "ItemCount", id),
            next = "重新调用 plan 检查购入物品、背包配置和出发条件。" }, Json);
    }

    private static double Budget(Dictionary<string, string> args) =>
        double.TryParse(Required(args, "budget"), NumberStyles.Float, CultureInfo.InvariantCulture, out var budget) &&
        double.IsFinite(budget) && budget > 0 ? budget : throw new ArgumentException("budget 必须是有限正数。");

    private static bool Matches(object service, object definition, string query) =>
        Text(definition, "Id").Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Render(service, Text(definition, "Name")).Contains(query, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Strings(object target, string name) => ((IEnumerable)Get(target, name)!).Cast<string>();

    private static int PositiveInt(string input, string name) => int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture,
        out var value) && value > 0 ? value : throw new ArgumentException($"{name} 必须为正整数。");

    private static Page<T> Paginate<T>(IEnumerable<T> rows, Dictionary<string, string> args, int size = 10)
    {
        var page = PositiveInt(args.GetValueOrDefault("page", "1"), "page");
        var entries = rows.ToArray();
        var offset = (long)(page - 1) * size;
        return new Page<T>(page, entries.Length, offset + size < entries.Length ? page + 1 : null,
            offset >= entries.Length ? [] : entries.Skip((int)offset).Take(size).ToArray());
    }

    private sealed record Page<T>(int page, int total, int? nextPage, T[] results);
    private sealed record ItemRequirement(string id, string name, object? owned, int packed, bool forSale, string? shopBlock, object? price);
    private sealed record RouteCheck(string destination, string name, string vehicle, string? vehicleName, bool vehicleOwned,
        ItemRequirement? vehicleRequirement, ItemRequirement[] requiredItems, object? estimate, string? reason);
}
