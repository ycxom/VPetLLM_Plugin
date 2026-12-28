using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using VPet_Simulator.Unified.Interface;
using VPetLLM.Core.Abstractions.Models;
using VPetLLM.Core.Services;
using VPetLLM.Core.Tools;
using VPetLLM.Utils.Common;
using Host = VPetLLM.VPetLLM;
using ScreenBridge = System.Func<int, System.Threading.CancellationToken, System.Threading.Tasks.Task<(string Message, byte[]? Png)>>;
using MessageContext = VPetLLM.Utils.System.ExecutionContext;
using Rate = VPetLLM.Utils.System.RateLimiter;
using Bridge = System.Func<System.Collections.Generic.IReadOnlyDictionary<string, string>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<(bool Success, string Message)>>;

// Offline only. Use the host's compiled tool and marker paths without starting VPet or loading player data.
const string key = "VPet.AndroidPhone.Control.v1";
var host = (Host)RuntimeHelpers.GetUninitializedObject(typeof(Host));
host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
var pet = DispatchProxy.Create<IPetHost, FakePet>();
typeof(UnifiedPlugin).GetField("<Host>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, pet);
var fake = (FakePet)pet;
var plugin = new AndroidPhonePlugin.AndroidPhonePlugin { Enabled = true };
var descriptions = new HashSet<string>();
var checks = 0;
void Check(bool ok, string test)
{
    if (!ok) throw new InvalidOperationException(test);
    checks++;
}

string[] languages = ["ja", "zh-hans", "zh-hant", "en"];
foreach (var language in languages)
{
    host.Settings.Language = language;
    Check(descriptions.Add(plugin.GetLocalizedDescription(host)), "localized description before initialization");
}
Check((await plugin.Function("action(setting)")).StartsWith("Error:"), "uninitialized store action");
plugin.Initialize(host);
foreach (var language in languages)
{
    host.Settings.Language = language;
    var schema = plugin.GetToolSchema();
    Check(schema.Summary == plugin.GetLocalizedDescription(host) && schema.Summary == plugin.Description, "language change");
    Check(schema.Summary.Contains("USB") && new[] { "USB", "status", "screen", "frame", "inspect", "input" }.All(schema.Remarks!.Contains), "USB operation and limits in every locale");
    Check(!schema.RequiresReplySession && schema.Forms.Single().Style == ToolCallStyle.NamedArguments, "single named form");
    var actions = schema.Forms.Single().Parameters.Single(p => p.Required).EnumValues;
    Check(actions?.Count == 13 && actions.Contains("screen") && schema.Forms.Single().Parameters.Any(p => p.Name == "frame" && !p.Required), "visual actions");
}
var definitions = NativeToolRegistry.Build([plugin]);
var marker = CommandFormatParser.ParseNewFormat(ToolSchemaRenderer.RenderAll([plugin])).Single();
Check(fake.Lookups == 0 && definitions.Single().Name == "androidphone", "metadata is independent of the phone");
Check(marker.CommandType == "plugin_androidphone" && marker.Parameters == "action(status)", "host marker example");
Check((await plugin.Function(marker.Parameters)).Contains("1.7.0"), "missing bridge");
fake.Resources[key] = (Func<object, CancellationToken, Task<(bool, string)>>)((_, _) => throw new Exception());
Check((await plugin.Function(marker.Parameters)).Contains("1.7.0"), "reject a variant delegate type");

IReadOnlyDictionary<string, string> last = null!;
fake.Resources[key] = (Bridge)((args, _) => { last = args; return Task.FromResult((true, "ok")); });
var native = await NativeToolInvoker.InvokeAsync(new NativeToolCall
{
    Name = plugin.Name, Id = "offline", Arguments = new JObject { ["action"] = "input", ["text"] = "a)b,( 😊" }
}, definitions, [plugin]);
Check(native.Succeeded && JObject.Parse(native.Content)["callId"]?.ToString() == "offline" && last["text"] == "a)b,( 😊", "native round trip");
foreach (var action in new[] { "status", "inspect", "home", "back", "recents", "backspace", "enter", "setting" })
    Check(await plugin.Function($"action({action})") == "ok" && last["action"] == action && last.Count == 1, action);
Check(await plugin.Function("action(input), text( 中(a, (b)), c )") == "ok" && last["text"] == " 中(a, (b)), c ", "nested text");
Check(await plugin.Function("""action(input), text("a)b, \"(c")""") == "ok" && last["text"] == "a)b, \"(c", "quoted text");
Check(await plugin.Function("action(launch), package(com.android.settings)") == "ok", "launch");
Check(await plugin.Function("action(tap), x(0), y(42), duration(50)") == "ok" && last["x"] == "0", "tap boundary");
Check(await plugin.Function($"action(input), text({new string('x', 256)})") == "ok", "text limit");
var swipe = JsonSerializer.SerializeToElement(new { action = "swipe", x = 1, y = 2, x2 = 3, y2 = 4, duration = 1500 });
var receipt = await plugin.ExecuteToolAsync("", swipe, default);
Check(receipt.Status == ToolExecutionStatus.Succeeded && last["duration"] == "1500" && last.Count == 6, "native swipe boundary");
Check(await plugin.Function("action(tap), x(321), y(40), frame(315)") == "ok" && last["frame"] == "315", "marker preserves image ID");
var framedSwipe = JsonSerializer.SerializeToElement(new { action = "swipe", x = 0, y = 1, x2 = 77, y2 = 45, frame = 7123 });
Check((await plugin.ExecuteToolAsync("", framedSwipe, default)).Status == ToolExecutionStatus.Succeeded && last["frame"] == "7123", "native image swipe");

var lookups = fake.Lookups;
foreach (var invalid in new[]
{
    "", "action(Status)", "action(shell)", "action(home), action(back)", "action(home), caller(yes)", "action(home),",
    "action(home) garbage", "action(home)action(back)", "action(tap), x(\"2\"), y(3)", "action(screen), x(1)",
    "action(tap), x(1), y(2), frame(\"1\")", "action(screen), frame(4)",
    "action(input), text(abc", "action(input), text(abc))", "action(input), text(abc), text(def)",
    "action(input), text(\"x\"oops)", "action(input), text(\"\\uDEAD\")",
    "action(input), text(\uDFFF)", "action(input), text(\"\uD801\")"
}) Check((await plugin.Function(invalid)).StartsWith("Error:"), "invalid marker");
foreach (var json in new[]
{
    "[]", "{}", """{"action":"status","action":"back"}""", """{"action":"tap","x":"0","y":1}""",
    """{"action":"screen","frame":3}""", """{"action":"tap","x":3,"y":2,"frame":"1"}""",
    """{"action":"tap","x":1.0,"y":2}""", """{"action":"back","caller":"yes"}""", """{"action":"input","text":true}""",
    """{"action":"input","text":"\uDEAD"}""", """{"action":"input","text":null}""", """{"action":"shell"}"""
}) Check((await plugin.ExecuteToolAsync("", JsonSerializer.Deserialize<JsonElement>(json), default)).Status == ToolExecutionStatus.Rejected, "invalid JSON");
Check(fake.Lookups == lookups, "malformed calls never reach DynamicResources");

var screen = JsonSerializer.SerializeToElement(new { action = "screen" });
host.Settings.Screenshot = new() { IsEnabled = false };
Check((await plugin.ExecuteToolAsync("", screen, default)).Status == ToolExecutionStatus.Rejected && fake.Lookups == lookups,
    "the host screenshot switch is checked before accessing the phone");
host.Settings.Screenshot.IsEnabled = true;
Check((await plugin.Function("action(screen)")).StartsWith("Error:") && fake.Lookups == lookups, "no detached marker pictures");
var sessionId = Guid.NewGuid();
MessageContext.CurrentMessageId.Value = sessionId;
Check((await plugin.Function("action(screen)")).Contains("1.12.0"), "old phone has no image interface");
byte[] png = [137, 80, 78, 71, 13, 10, 26, 10];
int imageCalls = 0, edge = -1;
fake.Resources[key + ".Screen"] = (ScreenBridge)((maxEdge, _) =>
{
    imageCalls++;
    edge = maxEdge;
    return Task.FromResult<(string, byte[]?)>(("width=3, height=5, frame=123", png));
});
Rate.Reset("see_screen");
Check(await plugin.Function("action(screen)") == "" && imageCalls == 1 && edge == ImageDownscaler.MaxDimension, "marker requests capped pixels and no duplicate text");
Dictionary<string, List<T>> Buffers<T>(string name) => (Dictionary<string, List<T>>)typeof(ResultAggregator)
    .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
Check(Buffers<string>("_buffers")["session:" + sessionId].Single().Contains("frame=123") &&
    Buffers<byte[]>("_imageBuffers")["session:" + sessionId].Single().SequenceEqual(png),
    "one caption and one image are tied to the calling message");
MessageContext.CurrentMessageId.Value = null;
var screenResult = await plugin.ExecuteToolAsync("photo", screen, default);
if (typeof(ToolExecutionResult).GetProperty("PngImage") is { } property)
    Check(screenResult.Status == ToolExecutionStatus.Succeeded && imageCalls == 2 && edge == 0 &&
        property.GetValue(screenResult) is byte[] image && image.SequenceEqual(png) && !JsonSerializer.Serialize(screenResult).Contains(Convert.ToBase64String(png)),
        "new native host receives pixels separately from receipt text");
else
    Check(screenResult.Status == ToolExecutionStatus.Rejected && screenResult.Message.Contains("action(screen)") && imageCalls == 1,
        "old native host suggests the marker without capturing or returning base64");
Rate.Reset("see_screen");
MessageContext.CurrentMessageId.Value = Guid.NewGuid();
fake.Resources[key + ".Screen"] = (ScreenBridge)((_, _) => Task.FromResult<(string, byte[]?)>(("permission denied", null)));
Check(await plugin.Function("action(screen)") == "Error: permission denied", "phone refusal keeps images private");
fake.Resources[key + ".Screen"] = (ScreenBridge)((_, _) =>
{
    host.Settings.Screenshot.IsEnabled = false;
    return Task.FromResult<(string, byte[]?)>(("stale", png));
});
Check((await plugin.Function("action(screen)")).StartsWith("Error:") &&
    !Buffers<byte[]>("_imageBuffers").ContainsKey("session:" + MessageContext.CurrentMessageId.Value),
    "do not deliver a late screenshot after the host setting changes");
MessageContext.CurrentMessageId.Value = null;
fake.Resources.Remove(key + ".Screen");

fake.Resources[key] = (Bridge)((args, _) => { last = args; return Task.FromResult((false, "denied by phone")); });
Check(await plugin.Function("action(tap), x(1), y(2), duration(49)") == "Error: denied by phone" && last["duration"] == "49",
    "marker forwards duration for the phone to check");
var incomplete = JsonSerializer.SerializeToElement(new { action = "swipe", x = 1, y = 2 });
var rejected = await plugin.ExecuteToolAsync("", incomplete, default);
Check(rejected.Status == ToolExecutionStatus.Rejected && rejected.Message == "denied by phone" && last.Count == 3,
    "native tool returns the current phone's decision for a partial gesture");
fake.Resources.Remove(key);
Check((await plugin.Function(marker.Parameters)).Contains("1.7.0"), "unloaded phone is not cached");
fake.Resources[key] = (Bridge)((_, _) => throw new InvalidOperationException("private exception"));
Check(!(await plugin.Function("action(status)")).Contains("private"), "do not leak exception details");

foreach (var reason in new[] { "disable", "unload", "reinitialize", "interrupt", "new turn", "caller", "timeout" })
{
    InterruptManager.BeginSession();
    plugin.Enabled = true;
    plugin.Initialize(host);
    using var caller = new CancellationTokenSource();
    var pending = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
    CancellationToken received = default;
    fake.Resources[key] = (Bridge)((_, token) => { received = token; return pending.Task; });
    if (reason == "caller")
    {
        var nativeCall = plugin.ExecuteToolAsync("", swipe, caller.Token);
        caller.Cancel();
        try { await nativeCall; throw new InvalidOperationException("caller cancellation ignored"); }
        catch (OperationCanceledException) { Check(received.IsCancellationRequested, "caller cancellation"); }
    }
    else
    {
        var call = plugin.Function("action(inspect)");
        if (reason == "disable") plugin.Enabled = false;
        if (reason == "unload") plugin.Unload();
        if (reason == "reinitialize") plugin.Initialize(host);
        if (reason == "interrupt") InterruptManager.Interrupt();
        if (reason == "new turn") { InterruptManager.BeginSession(); pending.SetResult((true, "stale")); }
        var result = await call.WaitAsync(TimeSpan.FromSeconds(6));
        Check(reason == "timeout" ? result.StartsWith("Error:") : result.Length == 0, reason);
        Check(reason == "new turn" || received.IsCancellationRequested, "cancel " + reason);
        if (reason is "disable" or "unload")
            Check((await plugin.ExecuteToolAsync("", swipe, default)).Status == ToolExecutionStatus.Rejected, "closed session");
    }
    pending.TrySetResult((true, "stale"));
}
plugin.Unload();
Console.WriteLine($"AndroidPhonePlugin offline checks passed ({checks}).");

public class FakePet : DispatchProxy
{
    public readonly Dictionary<string, object> Resources = [];
    public int Lookups;
    private bool _onUi;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "get_DynamicResources" && _onUi) { Lookups++; return Resources; }
        if (method?.Name != "RunOnUI") throw new InvalidOperationException(method?.Name);
        _onUi = true;
        try { return ((Delegate)args![0]!).DynamicInvoke(); }
        finally { _onUi = false; }
    }
}
