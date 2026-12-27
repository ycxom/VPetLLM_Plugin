using System.Text.Json;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Core.Abstractions.Models;
using VPetLLM.Utils.Common;
using Host = VPetLLM.VPetLLM;
using Bridge = System.Func<System.Collections.Generic.IReadOnlyDictionary<string, string>, System.Threading.CancellationToken,
    System.Threading.Tasks.Task<(bool Success, string Message)>>;

namespace AndroidPhonePlugin;

public sealed partial class AndroidPhonePlugin : IStructuredToolPlugin, ILocalizedDescription
{
    private const string BridgeKey = "VPet.AndroidPhone.Control.v1";
    private readonly object _gate = new();
    private volatile Host? _host;
    private volatile bool _enabled = true;
    private CancellationTokenSource? _lifetime;

    public string Name => "androidphone";
    public string Author => "ycxom";
    public string FilePath { get; set; } = "";
    public string Parameters => $"action({string.Join('/', Actions)}), package, text, x, y, x2, y2, duration, frame";
    public string Examples => "<|plugin_androidphone_begin|> action(status) <|plugin_androidphone_end|>";

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value) Unload();
        }
    }

    public void Initialize(Host plugin) => SetHost(plugin);
    public void Unload() => SetHost(null);

    private void SetHost(Host? host)
    {
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _lifetime;
            _host = Enabled ? host : null;
            _lifetime = _host is null ? null : new();
        }
        // A callback may re-enter the host. Never cancel under the lifecycle lock.
        try { previous?.Cancel(); }
        catch (AggregateException) { /* Never expose a callback's exception or input. */ }
        finally { previous?.Dispose(); }
    }

    public Task<ToolExecutionResult> ExecuteToolAsync(string callId, JsonElement arguments, CancellationToken cancellationToken) =>
        ExecuteAsync(PhoneArguments.FromJson(arguments), cancellationToken, marker: false);

    public async Task<string> Function(string arguments)
    {
        var result = await ExecuteAsync(PhoneArguments.FromMarker(arguments), default, marker: true).ConfigureAwait(false);
        // Empty replies are not sent back to a new turn. The store recognizes the Error prefix for setting.
        if (result.Status == ToolExecutionStatus.Succeeded || result.Message.Length == 0) return result.Message;
        return "Error: " + result.Message;
    }

    private async Task<ToolExecutionResult> ExecuteAsync(Dictionary<string, string>? fields, CancellationToken caller, bool marker)
    {
        caller.ThrowIfCancellationRequested();
        var session = InterruptManager.Token;
        var text = Text.For(_host?.Settings?.Language);
        // Only forward actions advertised to the model. The phone owns their parameters and permissions.
        if (fields is null || !fields.TryGetValue("action", out var action) || !Actions.Contains(action)
            || (action == "screen" && fields.Count != 1))
            return new(ToolExecutionStatus.Rejected, text.Invalid);

        Host host;
        CancellationToken lifetime;
        lock (_gate)
        {
            if (!Enabled || _host is null || _lifetime is null) return new(ToolExecutionStatus.Rejected, text.Disabled);
            host = _host;
            lifetime = _lifetime.Token;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime, session, caller);
        // Text-only vision analysis can finish through the host's background reply path.
        if (marker) stop.CancelAfter(TimeSpan.FromSeconds(action == "screen" ? 120 : 4));
        var token = stop.Token;

        // BeginSession replaces the host token without cancelling the old one.
        bool Stale() => !Enabled || _host != host || lifetime.IsCancellationRequested || session.IsCancellationRequested
            || session != InterruptManager.Token || InterruptManager.IsInterrupted;
        ToolExecutionResult Interrupted()
        {
            caller.ThrowIfCancellationRequested();
            return new(ToolExecutionStatus.Unknown, marker && Stale() ? "" : text.Interrupted);
        }

        try
        {
            if (action == "screen")
            {
                var result = await ReadScreenAsync(host, marker, token, Stale).ConfigureAwait(false);
                return token.IsCancellationRequested || Stale() ? Interrupted() : result;
            }
            // Resolve and start on the same UI turn. Never cache a delegate across Mod reloads.
            var pet = host.Host;
            var pending = pet?.RunOnUI(() =>
            {
                if (token.IsCancellationRequested || Stale()) return null;
                return pet.DynamicResources.TryGetValue(BridgeKey, out var api) && api?.GetType() == typeof(Bridge)
                    ? ((Bridge)api)(fields, token) : null;
            });
            if (token.IsCancellationRequested || Stale()) return Interrupted();
            if (pending is null) return new(ToolExecutionStatus.Rejected, text.Missing);

            var (success, message) = await pending.WaitAsync(token).ConfigureAwait(false);
            if (token.IsCancellationRequested || Stale() || string.IsNullOrWhiteSpace(message)) return Interrupted();
            return new(success ? ToolExecutionStatus.Succeeded : ToolExecutionStatus.Rejected, message);
        }
        catch (Exception)
        {
            // Host logs marker failures and remote clients can see tool results. Keep exceptions private.
            return Interrupted();
        }
    }
}
