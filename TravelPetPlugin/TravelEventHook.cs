using System.Collections;
using System.Collections.Specialized;
using System.Reflection;
using System.Text.Json;
using System.Windows.Threading;

namespace TravelPetIntegration;

/// <summary>
/// 挂钩 TravelService 的状态变更点和宿主活动日志，把 DLC 事件主动推送给 VPetLLM。
/// Harmony 后置挂在 Persist（所有状态转换的汇合点）和 RecordLog（活动记录）上。
/// Harmony 不可用时退回只监听宿主 ActivityLogs。
/// </summary>
internal sealed partial class TravelSession
{
    private object? _hookedService;
    private INotifyCollectionChanged? _watchedLogs;
    private TravelSnapshot _last;
    private int _insideHook;
    private object? _officialApi;
    private DispatcherTimer? _eventMonitor;
    private (object Source, string Trip, string Event)? _notifiedRoad;
    private Func<bool>? _eventMonitoringEnabled;

    internal event Action<string>? EventRaised;

    private readonly record struct TravelSnapshot(string State, bool Paused, string Trip, string Event, string Node, int History)
    {
        public static TravelSnapshot Capture(object service)
        {
            var trip = Get(service, "Trip");
            // 空闲/已结算时 Trip 为 null，快照必须允许无行程。
            return new TravelSnapshot(Text(service, "State"), Get(service, "IsPaused") is true, Text(trip, "Id"),
                Text(trip, "ActiveEventId"), Text(trip, "StoryNodeId"),
                trip is null ? 0 : ((IList)Get(trip, "StoryHistory")!).Count);
        }
    }

    private static object? FindOfficialApi(object window)
    {
        var resources = window.GetType().GetProperty("DynamicResources", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(window);
        return resources is IDictionary dictionary &&
               dictionary["VPet.TravelPet.Api"] is { } api &&
               api.GetType().GetInterface("VPet.TravelPet.Interface.ITravelPetApi") is not null ? api : null;
    }

    private static Type OfficialTravelContract(object api) =>
        api.GetType().GetInterface("VPet.TravelPet.Interface.ITravelPetApi")!;

    private static object? CallOfficial(object api, string method, params object?[] args) =>
        OfficialTravelContract(api).GetMethod(method)!.Invoke(api, args);

    internal void StartEventMonitoring(Dispatcher dispatcher, Action refresh, Func<bool> enabled)
    {
        StopEventMonitoring();
        _eventMonitoringEnabled = enabled;
        _eventMonitor = new DispatcherTimer(DispatcherPriority.Normal, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _eventMonitor.Tick += (_, _) => refresh();
        _eventMonitor.Start();
        refresh();
    }

    internal void StopEventMonitoring()
    {
        _eventMonitor?.Stop();
        _eventMonitor = null;
        _eventMonitoringEnabled = null;
        DetachOfficialEvents();
        DetachEvents();
        if (_watchedLogs is not null) _watchedLogs.CollectionChanged -= OnActivityLogsChanged;
        _watchedLogs = null;
        _notifiedRoad = null;
    }

    /// <summary>挂接当前 DLC，补查插件初始化或切档期间出现的路遇。</summary>
    internal bool EnsureHooked(object window)
    {
        var activityLogs = window.GetType().GetProperty("ActivityLogs", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(window);
        if (_watchedLogs is null && activityLogs is INotifyCollectionChanged logs)
        {
            _watchedLogs = logs;
            logs.CollectionChanged += OnActivityLogsChanged;
        }
        if (FindOfficialApi(window) is { } api)
        {
            if (!ReferenceEquals(_officialApi, api))
            {
                DetachOfficialEvents();
                DetachEvents();
                _officialApi = api;
                OfficialTravelContract(api).GetEvent("RoadEventTriggered")!.AddEventHandler(api, (Action<string>)OnOfficialRoadEvent);
                OfficialTravelContract(api).GetEvent("SaveReloaded")!.AddEventHandler(api, (Action)OnOfficialSaveReloaded);
            }
            CheckOfficialRoadEvent();
            return true;
        }

        DetachOfficialEvents();
        var service = FindService(window);
        if (!ReferenceEquals(service, _hookedService))
        {
            DetachEvents();
            if (service is not null) Attach(service);
        }
        if (service is null) return true;
        CheckLegacyRoadEvent(service);
        return TravelHarmonyHooks.Install(service.GetType().Assembly);
    }

    private void DetachOfficialEvents()
    {
        if (_officialApi is not { } api) return;
        _officialApi = null;
        var contract = OfficialTravelContract(api);
        contract.GetEvent("RoadEventTriggered")!.RemoveEventHandler(api, (Action<string>)OnOfficialRoadEvent);
        contract.GetEvent("SaveReloaded")!.RemoveEventHandler(api, (Action)OnOfficialSaveReloaded);
        _notifiedRoad = null;
        _officialChoices.Clear();
    }

    private bool CanPushEvent => Settings.PushEvents && (_eventMonitoringEnabled?.Invoke() ?? true);

    private void OnOfficialRoadEvent(string id) => ScheduleOfficialRoadCheck();

    private void OnOfficialSaveReloaded()
    {
        ScheduleOfficialRoadCheck(saveReloaded: true);
    }

    private void ScheduleOfficialRoadCheck(bool saveReloaded = false)
    {
        // The public callback can fire before the current snapshot has been published.
        _eventMonitor?.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (saveReloaded)
            {
                _notifiedRoad = null;
                _officialChoices.Clear();
            }
            try { CheckOfficialRoadEvent(); }
            catch (Exception ex) when (ex is TargetInvocationException or MissingMemberException or InvalidOperationException)
            { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }));
    }

    private void CheckOfficialRoadEvent()
    {
        if (_officialApi is not { } api || !CanPushEvent ||
            OfficialTravelContract(api).GetProperty("IsReady")!.GetValue(api) is not true) return;
        var story = CallOfficial(api, "GetStoryState");
        if (story is null || Get(story, "RoadEvent") is not { } road)
        {
            _notifiedRoad = null;
            return;
        }
        var status = CallOfficial(api, "GetStatus");
        if (status is null) return;
        var id = Text(road, "Id");
        var key = (api, Text(status, "TripId"), id);
        if (id.Length == 0 || key == _notifiedRoad || Get(status, "IsPaused") is true) return;
        var options = Settings.AutoChoose ? BuildOfficialRoadOptions(api, status, road) : [];
        var text = Text(road, "Text");
        if (text.Length == 0) text = Text(road, "Name");
        if (text.Length == 0) text = id;
        var expires = Get(road, "ExpiresUtc") as DateTime?;
        _notifiedRoad = key;
        EventRaised?.Invoke(JsonSerializer.Serialize(new
        {
            @event = "road_event", text, options, detail = id,
            decision = options.Count > 0 ? RoadDecision : null,
            timeLeftSeconds = expires is { } deadline ? (int?)Math.Max(0, (deadline - DateTime.UtcNow).TotalSeconds) : null
        }, Json));
    }

    private const string RoadDecision = "请根据当前事件和用户偏好选一项，用 travel_pet_choose 提交 choice 令牌一次。用户要求手动选择时，留给用户操作。";

    private void CheckLegacyRoadEvent(object service)
    {
        if (!CanPushEvent) return;
        var snapshot = TravelSnapshot.Capture(service);
        if (snapshot.Event.Length == 0)
        {
            _notifiedRoad = null;
            return;
        }
        var key = (service, snapshot.Trip, snapshot.Event);
        if (key == _notifiedRoad || snapshot.Paused) return;
        var text = Describe(service, snapshot);
        if (string.IsNullOrWhiteSpace(text)) return;
        _notifiedRoad = key;
        // Older DLCs expire on arrival or on a short timer. Their native OpenRoadEvent
        // clears that timer, so the event survives dispatch and model latency.
        if (Settings.AutoChoose && Get(service, "Trip") is { } trip && Get(trip, "EventExpiresUtc") is DateTime &&
            Pending(service, trip, snapshot.State, snapshot.Paused) is { } pending &&
            pending.Options.Cast<object>().Any(option => Call(service, "CanChoose", option) is true))
        {
            try { Call(service, "OpenRoadEvent", snapshot.Event); }
            catch (Exception ex) when (ex is TargetInvocationException or MissingMemberException)
            { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }
        Raise("road_event", text);
    }

    /// <summary>DLC 重载存档或换档时会换一个新的 TravelService，需要重新挂接。</summary>
    private void ReattachIfReplaced(object service)
    {
        if (ReferenceEquals(_hookedService, service)) return;
        if (_hookedService is not null) DetachEvents();
        if (service is not null) Attach(service);
    }

    private object? FindService(object window)
    {
        var dlc = ((IEnumerable?)Get(window, "Plugins"))?.Cast<object>().FirstOrDefault(plugin =>
            plugin.GetType().FullName == "VPet.TravelPet.TravelPet" && plugin.GetType().Assembly.GetName().Name == DlcAssembly);
        return dlc is null || Field(dlc, "ending") is true ? null : Field(dlc, "travel");
    }

    private void Attach(object service)
    {
        _hookedService = service;
        _last = TravelSnapshot.Capture(service);
        Subscribe(service, "Paused", nameof(OnServicePaused));
        Subscribe(service, "ReturnedToIdle", nameof(OnServiceReturnedIdle));
    }

    private void DetachEvents()
    {
        if (_hookedService is null) return;
        Unsubscribe(_hookedService, "Paused", nameof(OnServicePaused));
        Unsubscribe(_hookedService, "ReturnedToIdle", nameof(OnServiceReturnedIdle));
        _hookedService = null;
    }

    private void Subscribe(object service, string name, string handler)
    {
        var info = service.GetType().GetEvent(name);
        if (info is null) return;
        var method = typeof(TravelSession).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (method.CreateDelegate(info.EventHandlerType!, this) is { } del) info.AddEventHandler(service, del);
    }

    private void Unsubscribe(object service, string name, string handler)
    {
        var info = service.GetType().GetEvent(name);
        if (info is null) return;
        var method = typeof(TravelSession).GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (method.CreateDelegate(info.EventHandlerType!, this) is { } del) info.RemoveEventHandler(service, del);
    }

    private void OnServicePaused(string reason)
    {
        if (_insideHook > 0 || _hookedService is null) return;
        Raise("paused", reason);
    }

    private void OnServiceReturnedIdle()
    {
        if (_insideHook > 0 || _hookedService is null) return;
        Raise("returned_idle", "旅行结算完毕，桌宠回到待机状态。");
    }

    /// <summary>Harmony 后置：Persist 是所有状态转换的汇合点。按快照差异只发出真实变化。</summary>
    internal static void AfterPersist(object __instance)
    {
        var session = TravelHarmonyHooks.Current;
        if (session is null || !ReferenceEquals(session._hookedService, __instance)) return;
        session.OnPersist(__instance);
    }

    /// <summary>Harmony 后置：RecordLog 是 DLC 所有可读事件的来源，含文本和参数。</summary>
    internal static void AfterRecordLog(object __instance, string type, DateTime? utcTime, bool pushToHost, string[] description)
    {
        var session = TravelHarmonyHooks.Current;
        if (session is null || !ReferenceEquals(session._hookedService, __instance)) return;
        session.OnRecordLog(__instance, type, description);
    }

    private void OnPersist(object service)
    {
        if (_insideHook > 0) return;
        _insideHook++;
        try
        {
            var now = TravelSnapshot.Capture(service);
            var before = _last;
            _last = now;
            CheckLegacyRoadEvent(service);
            if (now.Trip.Length == 0 || now.Trip != before.Trip) return;
            // 一条 Persist 只报一件事，按状态择一：
            // 路遇打开 → road_event；路遇关闭且剧情前进（Arrive 会先清路遇再进首个节点）→ story_node；
            // 仅路遇关闭 → event_closed。
            var storyMoved = now.Node != before.Node || now.History != before.History;
            if (now.Event.Length == 0 && storyMoved)
                Raise("story_node", Describe(service, now));
            else if (now.Event.Length == 0 && now.Event != before.Event)
                Raise("event_closed", Describe(service, now));
        }
        finally { _insideHook--; }
    }

    private void OnRecordLog(object service, string type, string[] description)
    {
        if (_insideHook > 0 || !type.StartsWith("travel_", StringComparison.Ordinal) && type != "take_travelbag") return;
        _insideHook++;
        try
        {
            var log = Activator.CreateInstance(LogType(service), type, false, description);
            var text = Call(service, "FormatActivityLog", log) as string ?? string.Join(" | ", description);
            var kind = type switch
            {
                "travel_start" => "started",
                "travel_arrive" => "arrived",
                "travel_end" => "settlement",
                "travel_road_event" => "road_event_result",
                "travel_use_item" => "item_used",
                "travel_item_broken" => "item_broken",
                "travel_consume_item" => "item_consumed",
                "travel_arrival_item" => "arrival_item",
                "travel_auto_item" => "auto_item",
                "travel_pause" => "paused",
                "travel_resume" => "resumed",
                "travel_autopilot" => "autopilot",
                "travel_road_event_timeout" or "travel_road_event_timeout_effect" => "road_event_timeout",
                _ => type
            };
            Raise(kind, text, type);
        }
        catch (Exception ex) when (ex is MissingMemberException or ArgumentException or TargetInvocationException)
        {
            Raise(type, string.Join(" | ", description), type);
        }
        finally { _insideHook--; }
    }

    private static Type LogType(object service) => service.GetType().Assembly.GetType("VPet.TravelPet.Services.TravelService")!.GetMethod("FormatActivityLog")!.GetParameters()[0].ParameterType;

    private static string Describe(object service, TravelSnapshot now)
    {
        var pending = Pending(service, Get(service, "Trip")!, now.State, now.Paused);
        if (pending is not null) return Render(service, Text(pending.Definition, "Text"));
        if (now.State == "Story") return "剧情推进到下一段。";
        if (now.State == "Settlement") return "旅行结束，等待结算。";
        return string.Empty;
    }

    private void Raise(string kind, string text, object? detail = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        // 把当前可选项一起送出：模型收到事件就能直接 choose，不必先额外调用一次 status。
        string payload;
        try
        {
            payload = _hookedService is null
                ? JsonSerializer.Serialize(new { @event = kind, text, detail, utc = DateTime.UtcNow }, Json)
                : EventPayload(_hookedService, kind, text, detail);
        }
        catch (Exception ex) when (ex is TargetInvocationException or MissingMemberException or ArgumentException)
        {
            payload = JsonSerializer.Serialize(new { @event = kind, text, detail, utc = DateTime.UtcNow }, Json);
        }
        EventRaised?.Invoke(payload);
    }

    /// <summary>
    /// 系统提示里的事件提示行。PushEvents 关闭时不向模型推送事件；
    /// AllowBuy/AllowDrive 关闭时补一句约束，避免模型在事件决策里越权。
    /// </summary>
    internal string EventHint
    {
        get
        {
            if (!Settings.PushEvents)
                return "用户已在设置里关闭了旅行事件推送：不要主动操作旅行，等用户提出需求再回应。";
            var limits = new List<string>();
            if (!Settings.AllowDrive) limits.Add("不要自主出发、暂停、继续或返回");
            if (!Settings.AllowBuy) limits.Add("不要自主购买");
            if (!Settings.AllowUseItem) limits.Add("不要自主使用道具或喂食");
            return limits.Count == 0 ? "" : $"用户已限制旅行操作：{string.Join("、", limits)}，这些动作只能在用户明确要求时执行。";
        }
    }

    /// <summary>回退路径：宿主把 DLC 的 pushToHost 日志加进 ActivityLogs，按类型过滤。</summary>
    private void OnActivityLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || _insideHook > 0 ||
            (_officialApi is null && TravelHarmonyHooks.IsInstalled)) return;
        _insideHook++;
        try
        {
            foreach (var item in e.NewItems!.Cast<object>())
            {
                var type = Text(item, "Type");
                if (!type.StartsWith("travel_", StringComparison.Ordinal) && type != "take_travelbag") continue;
                var description = Get(item, "Description");
                var text = description is IEnumerable parts ? string.Join(" | ", parts.Cast<object>()) : Text(item, "Description");
                Raise(type switch { "travel_start" => "started", "travel_arrive" => "arrived", "travel_end" => "settlement", _ => type }, text, type);
            }
        }
        finally { _insideHook--; }
    }
}

/// <summary>
/// HarmonyLib 类型只出现在这个类里。宿主进程里若有其他 MOD 先加载了不兼容的 Harmony，
/// JIT 本类时会抛类型加载异常，调用方须捕获并退回活动日志监听。
/// </summary>
internal static class TravelHarmonyHooks
{
    private static TravelSession? _current;
    internal static TravelSession? Current => _current;

    internal static bool IsInstalled { get; private set; }

    /// <summary>SteamAppId 兜底补丁是否已安装；与 IsInstalled 独立，一个装不上不影响另一个。</summary>
    internal static bool SteamAppIdPatched { get; private set; }

    /// <summary>DLC 认可的正式版 appid；SteamClient 读不到时的默认回退值。</summary>
    internal const uint OfficialSteamAppId = 1920960u;
    internal const uint DemoSteamAppId = 2293870u;

    /// <summary>抛出的异常由调用方处理；重复调用幂等。</summary>
    internal static bool Install(Assembly dlcAssembly)
    {
        if (IsInstalled) return true;
        var harmony = new HarmonyLib.Harmony("VPetLLM.TravelPetPlugin");
        var serviceType = dlcAssembly.GetType("VPet.TravelPet.Services.TravelService", true)!;
        var persist = HarmonyLib.AccessTools.Method(serviceType, "Persist");
        var recordLog = HarmonyLib.AccessTools.Method(serviceType, "RecordLog");
        if (persist is null || recordLog is null) return false;
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        harmony.Patch(persist, postfix: new HarmonyLib.HarmonyMethod(typeof(TravelSession).GetMethod(nameof(TravelSession.AfterPersist), flags)));
        harmony.Patch(recordLog, postfix: new HarmonyLib.HarmonyMethod(typeof(TravelSession).GetMethod(nameof(TravelSession.AfterRecordLog), flags)));
        IsInstalled = true;
        InstallSteamAppId(harmony, dlcAssembly);
        return true;
    }

    /// <summary>
    /// 兜底：汉化/自制/非 Steam 启动器下，宿主 MainWindow 的 SteamAppId 可能为 0，
    /// 导致 DLC 的 CanAuthenticate 判 false、真实下单链路走不通。这里后置补丁该 getter，
    /// 当原值既非正式版(1920960)也非 Demo(2293870) 时，改读 Steamworks.SteamClient.AppId；
    /// 读不到就回退到正式版 appid。原始值本就正确(真实 Steam 版)时完全不动。
    /// 仅当宿主 Interface 确有该属性(能正常重载经 Steamworks)时才 patch；失败不影响其它钩子。
    /// </summary>
    private static bool InstallSteamAppId(HarmonyLib.Harmony harmony, Assembly dlcAssembly)
    {
        if (SteamAppIdPatched) return true;
        try
        {
            // MainWindow 在 VPet-Simulator.Windows（WPF 主程序集）里，DLC 只引用了 Interface 程序集，
            // 所以不能只扫 DLC 的引用。宿主运行时一定已加载过 WPF 主程序集，优先从已加载程序集找，
            // 找不到再按候选名 Load。
            var windowType = FindMainWindowType();
            var getter = windowType is null ? null : HarmonyLib.AccessTools.PropertyGetter(windowType, "SteamAppId");
            if (getter is null || getter.ReturnType != typeof(uint)) return false;
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            harmony.Patch(getter, postfix: new HarmonyLib.HarmonyMethod(typeof(TravelHarmonyHooks).GetMethod(nameof(AfterSteamAppId), flags)));
            SteamAppIdPatched = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Type? FindMainWindowType()
    {
        const string typeName = "VPet_Simulator.Windows.MainWindow";
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Select(asm => { try { return asm.GetType(typeName, false); } catch { return null; } })
            .FirstOrDefault(t => t is not null);
        if (loaded is not null) return loaded;
        foreach (var name in new[] { "VPet-Simulator.Windows", "VPet_Simulator.Windows" })
        {
            try
            {
                var t = Assembly.Load(name).GetType(typeName, false);
                if (t is not null) return t;
            }
            catch { }
        }
        return null;
    }

    /// <summary>已解析的 SteamClient.AppId getter（惰性、只解析一次；null 表示不可用）。</summary>
    private static bool _steamAppIdResolved;
    private static Func<uint>? _steamAppIdReader;

    private static void AfterSteamAppId(object __instance, ref uint __result)
    {
        if (__result == OfficialSteamAppId || __result == DemoSteamAppId) return;
        __result = ResolveSteamAppId() ?? OfficialSteamAppId;
    }

    /// <summary>经反射读 Steamworks.SteamClient.AppId（避免编译期强依赖 Facepunch/Steamworks 版本）。</summary>
    private static uint? ResolveSteamAppId()
    {
        if (!_steamAppIdResolved)
        {
            _steamAppIdResolved = true;
            try
            {
                var asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Facepunch.Steamworks.Win64")
                    ?? Assembly.Load("Facepunch.Steamworks.Win64");
                var appIdProp = asm?.GetType("Steamworks.SteamClient")?.GetProperty("AppId", BindingFlags.Public | BindingFlags.Static);
                var value = appIdProp?.GetValue(null);
                if (value is not null)
                {
                    var appId = Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture);
                    if (appId != 0) _steamAppIdReader = () => Convert.ToUInt32(value, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            catch
            {
                _steamAppIdReader = null;
            }
        }
        return _steamAppIdReader?.Invoke();
    }

    internal static void Bind(TravelSession session) => _current = session;

    internal static void Unbind(TravelSession session)
    {
        if (ReferenceEquals(_current, session)) _current = null;
    }
}
