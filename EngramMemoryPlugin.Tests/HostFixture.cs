using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Automation;
using System.Windows.Controls;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;
using VPetLLM.Core.Abstractions.Base;
using VPetLLM.Core.Data.Managers;
using VPetLLM.Core.Services;
using VPetLLM.Infrastructure.Logging;
using VPetLLM.Services;
using VPetLLM.Utils.Common;
using VPetLLM.Utils.Plugin;
using Host = VPetLLM.VPetLLM;
using Plugin = EngramMemoryPlugin.EngramMemoryPlugin;

// Use the compiled host's lifecycle, plugin lookup, recall timeout and system-message builder.
// Never invoke its app startup, config helper or HistoryManager constructor (uses Documents).
sealed class HostFixture : ChatCoreBase, IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Dispatcher = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly FieldInfo SendStub = typeof(ChatDispatcher).GetField("_sendStub", Dispatcher)!;
    private readonly object _mirror;
    private readonly Host _host = (Host)RuntimeHelpers.GetUninitializedObject(typeof(Host));
    public readonly Plugin Plugin = new() { Enabled = true };
    public readonly ProcessingLifecycleManager Lifecycle;
    public readonly List<string> Logs = [];
    public VPetLLM.Setting HostSettings => _host.Settings;
    public override string Name => "offline";

    public HostFixture(Uri endpoint, string token = "offline-fixture", string? testDirectory = null)
    {
        _host.ChatCore = this;
        _host.Settings = (VPetLLM.Setting)RuntimeHelpers.GetUninitializedObject(typeof(VPetLLM.Setting));
        HostSettings.EnableState = true;
        var history = (HistoryManager)RuntimeHelpers.GetUninitializedObject(typeof(HistoryManager));
        typeof(HistoryManager).GetField("_historyLock", Private)!.SetValue(history, new object());
        history.ReplaceHistory([]);
        var overflow = (OverflowManager)RuntimeHelpers.GetUninitializedObject(typeof(OverflowManager));
        typeof(OverflowManager).GetField("_mirrorBackfillRunning", Private)!.SetValue(overflow, 1);
        typeof(OverflowManager).GetField("_settings", Private)!.SetValue(overflow, HostSettings);
        typeof(OverflowManager).GetField("_providerName", Private)!.SetValue(overflow, Name);
        typeof(ChatCoreBase).GetField("<HistoryManager>k__BackingField", Private)!.SetValue(this, history);
        typeof(ChatCoreBase).GetField("<OverflowManager>k__BackingField", Private)!.SetValue(this, overflow);
        typeof(ChatCoreBase).GetField("<SystemMessageProvider>k__BackingField", Private)!
            .SetValue(this, new SystemMessageProvider(null!, null!, null!));

        typeof(Host).GetField("_logger", Private)!.SetValue(_host, DispatchProxy.Create<IStructuredLogger, HostProxy>());
        Lifecycle = new ProcessingLifecycleManager(_host);
        typeof(Plugin).GetField("_host", Private)!.SetValue(Plugin, _host);
        var field = typeof(Plugin).GetField("_mirror", Private)!;
        var path = Path.Combine(testDirectory ?? AppContext.BaseDirectory, "test-mirror.sqlite3");
        _mirror = Activator.CreateInstance(field.FieldType, path, (Action<string>)Logs.Add)!;
        field.SetValue(Plugin, _mirror);
        Configure(endpoint, token);
        PluginManager.Plugins.Add(Plugin);
        // This is the host's dispatcher test hook. Stop at the system prompt, before a model is called.
        Func<string, IReadOnlyList<byte[]>?, bool, Task<string>> send = (text, _, retry) => Chat(text, retry);
        SendStub.SetValue(null, send);
    }

    public void Configure(Uri? endpoint, string token = "offline-fixture") => _mirror.GetType().GetMethod("Configure")!
        .Invoke(_mirror, [endpoint, token, "installation"]);

    public void SetMood(double feeling)
    {
        _host.MW = DispatchProxy.Create<IMainWindow, HostProxy>();
        ((HostProxy)_host.MW).Core.Save = new GameSave { Feeling = feeling };
    }

    public Task CheckPanelAsync(string conversationId)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var language in new[] { "zh-hans", "zh-hant", "en", "ja" })
                {
                    HostSettings.Language = language;
                    var panel = (ScrollViewer)Plugin.CreatePanel();
                    panel.Measure(new System.Windows.Size(375, 480));
                    var inputs = ((StackPanel)panel.Content).Children.OfType<TextBox>();
                    var field = inputs.Single(t => t.IsReadOnly);
                    if (field.Text != conversationId || string.IsNullOrEmpty(AutomationProperties.GetName(field)))
                        throw new InvalidOperationException("Binding ID or accessible label mismatch for " + language);
                }
                completion.SetResult();
            }
            catch (Exception e) { completion.SetException(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    public async Task BeginAsync(string input)
    {
        ChatDispatcher.BeginRound();
        await Lifecycle.NotifyProcessingStartAsync(input);
    }

    public Task<string> DispatchAsync(string input)
    {
        // Use the exact internal entry point and callbacks used by TalkBox.Responded.
        Func<Task> before = () => Lifecycle.NotifyProcessingStartAsync(input);
        Func<Task> after = () => Lifecycle.NotifyProcessingCompleteAsync();
        return (Task<string>)typeof(ChatDispatcher).GetMethod("SubmitAsync", Dispatcher)!.Invoke(null,
            [false, input, ChatPriority.User, null, "TalkBox.Responded", false, false, true, before, after, CancellationToken.None])!;
    }

    public async Task<string> LocalAsync(string input)
    {
        await BeginAsync(input);
        var system = await Chat(input.Trim());
        await Lifecycle.NotifyProcessingCompleteAsync();
        return system;
    }

    public override Task<string> Chat(string prompt) => Chat(prompt, false);
    public override async Task<string> Chat(string prompt, bool isRetry)
    {
        var result = await GetCoreHistoryCommonAsync(false, isRetry ? null : prompt);
        return result.History.Single(m => m.Role == "system").Content ?? "";
    }

    public override Task<string> Summarize(string systemPrompt, string userContent, string purpose) =>
        throw new InvalidOperationException("No LLM calls in offline tests.");

    public void Dispose()
    {
        SendStub.SetValue(null, null);
        PluginManager.Plugins.Remove(Plugin);
        Plugin.Unload();
    }
}

public class HostProxy : DispatchProxy
{
    public GameCore Core { get; } = new();
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "get_Core" ? Core : null;
}
