using System.Collections;
using System.Reflection;
using System.Text.Json;

namespace TravelPetIntegration;

internal sealed partial class TravelSession
{
    private static string FoodShop(object window, object service, Dictionary<string, string> args)
    {
        var balance = (double)Get(HostValue(Field(service, "host")!, "Pet")!, "Money")!;
        var query = args.GetValueOrDefault("item", "");
        var catalog = FoodStock(window).Where(food => Text(food, "Name").Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Text(food, "TranslateName").Contains(query, StringComparison.OrdinalIgnoreCase)).Select(food =>
        {
            var name = Text(food, "Name");
            var price = (double)Get(food, "Price")!;
            return new { name, displayName = Text(food, "TranslateName"), price, owned = Call(service, "FoodCount", name),
                food = Get(food, "StrengthFood"), drink = Get(food, "StrengthDrink"), weightKg = Call(service, "FoodWeight", name),
                reason = FoodShopBlock(window, service, food) ?? (balance < price ? "金钱不足。" : null) };
        });
        return JsonSerializer.Serialize(new { balance, catalog = Paginate(catalog, args) }, Json);
    }

    private static string BuyFood(object window, object service, Dictionary<string, string> args)
    {
        var name = Required(args, "item");
        var count = PositiveInt(Required(args, "count"), "count");
        var budget = Budget(args);
        if (count > 100) return "每次购买普通食品最多 100 件。";
        var food = FoodStock(window).FirstOrDefault(food => Text(food, "Name") == name);
        if (food is null) return "未找到该食品，请用 food_shop 返回的名称。";
        if (FoodShopBlock(window, service, food) is { } reason) return reason;
        var cost = (double)Get(food, "Price")! * count;
        if (!double.IsFinite(cost) || cost > budget) return "本次购买超过指定预算。";
        var pet = HostValue(Field(service, "host")!, "Pet")!;
        var money = (double)Get(pet, "Money")!;
        if (cost > money) return "金钱不足。";
        if (count > int.MaxValue - (int)Call(service, "FoodCount", name)!) return "购买后库存数量超出范围。";

        var shop = Get(window, "winBetterBuy");
        if (shop is null) return "宿主食品商店尚未就绪。";
        // 当前 VPet Windows 宿主没有 PurchaseItem；直接走 IMainWindow.TakeItemHandle 发放食品并入库，
        // 经 ItemsAdd 写入存档，再 Save 落盘。费用从宠物余额扣除。
        var windowType = window.GetType();
        var takeHandle = windowType.GetMethod("TakeItemHandle", BindingFlags.Instance | BindingFlags.Public)
            ?? throw new MissingMethodException("宿主 TakeItemHandle() 不可用。");
        var itemsAdd = windowType.GetMethods()
            .SingleOrDefault(method => method.Name == "ItemsAdd" && method.GetParameters() is [var parameter])
            ?? throw new MissingMethodException("宿主 ItemsAdd() 不可用。");
        var save = windowType.GetMethod("Save", Type.EmptyTypes) ?? throw new MissingMethodException("宿主 Save() 不可用。");
        var stock = Call(food, "Clone")!;
        var stockCount = stock.GetType().GetProperty("Count") ?? throw new MissingMemberException("食品数量不可写。");
        stockCount.SetValue(stock, count);
        if (!itemsAdd.GetParameters()[0].ParameterType.IsInstanceOfType(stock)) return "宿主不支持该食品入库。";
        takeHandle.Invoke(window, [food, count, "VPetLLM TravelPet"]);
        itemsAdd.Invoke(window, [stock]);
        pet.GetType().GetProperty("Money")!.SetValue(pet, money - cost);
        save.Invoke(window, null);
        return JsonSerializer.Serialize(new { purchased = name, count, cost, balance = Get(pet, "Money"), owned = Call(service, "FoodCount", name),
            next = "重新调用 plan 并把购入食品加到 foods。" }, Json);
    }

    private static IEnumerable<object> FoodStock(object window) => ((IEnumerable)Get(window, "Foods")!).Cast<object>()
        .Where(food => (double)Get(food, "Price")! > 0 &&
            ((double)Get(food, "StrengthFood")! > 0 || (double)Get(food, "StrengthDrink")! > 0));

    private static string? FoodShopBlock(object window, object service, object food)
    {
        if (Get(service, "DataEnabled") is not true) return "当前是观光模式。";
        var holiday = Get(food, "Holiday");
        var photo = food.GetType().Assembly.GetType("VPet_Simulator.Windows.Interface.Photo+UnlockCondition", true)!;
        if (photo.InvokeMember("GetHolidayCheck", BindingFlags.Public | BindingFlags.Static | BindingFlags.InvokeMethod,
            null, null, [holiday, 30, Get(window, "GameSavesData")]) is not true) return "当前未满足食品的节日上架条件。";
        if (Get(window, "HashCheck") is true && Call(food, "IsOverLoad") is true) return "此食品需要在游戏商店手动确认。";
        return null;
    }
}
