using EngramMemoryPlugin.Storage;
using System.IO;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Infrastructure.Configuration;
using VPetLLM.Utils.Common;
using Host = VPetLLM.VPetLLM;

namespace EngramMemoryPlugin;

public sealed partial class EngramMemoryPlugin : IMemoryMirrorPlugin, IProcessingLifecyclePlugin, IPluginWithData, IPluginTab, ILocalizedDescription
{
    private const string ConfigurationName = nameof(EngramMemoryPlugin);
    private sealed record LocalTurn(CancellationToken Session, string Input, CancellationToken Destination);
    private LocalTurn? _localTurn;
    private EngramMirror? _mirror;
    private Host? _host;
    private Settings _settings = new();

    public string Name => "engram_memory";
    public string Author => "ycxom";
    public string Description => Text.For(_host?.Settings.Language).Description;
    public string Parameters => "";
    public string Examples => "";
    public bool Enabled { get; set; }
    public string FilePath { get; set; } = "";
    public string PluginDataDir { get; set; } = "";
    public string TabTitle => "Engram";
    public string? MirrorTargetKey => Volatile.Read(ref _mirror)?.TargetKey;

    public string GetLocalizedDescription(Host host) => Text.For(host.Settings.Language).Description;

    public void Initialize(Host plugin)
    {
        _host = plugin;
        _settings = PluginConfigHelper.Load<Settings>(ConfigurationName);
        var mirror = new EngramMirror(Path.Combine(PluginDataDir, "mirror.sqlite3"), message => plugin.Log(message));
        try
        {
            if (TryGetEndpoint(_settings.ServerUrl, _settings.AdapterToken, out var endpoint))
                mirror.Configure(endpoint, _settings.AdapterToken, _settings.InstallationId);
            Interlocked.Exchange(ref _mirror, mirror)?.Dispose();
        }
        catch
        {
            mirror.Dispose();
            throw;
        }
    }

    public void Unload()
    {
        Interlocked.Exchange(ref _mirror, null)?.Dispose();
        Interlocked.Exchange(ref _localTurn, null);
        _host = null;
    }

    // Both bridges call SendChat under the local history scope. Never attach local
    // cloud memories to those requests, including when the dispatcher merged them.
    private static bool ContainsRemoteInput(string text) =>
        text.Contains("[RemoteChat User]", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("[OneBot Group:", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("[OneBot User:", StringComparison.OrdinalIgnoreCase);

    public void Archive(string scope, string archiveId, string summary)
    {
        if (!string.IsNullOrWhiteSpace(summary) && !ContainsRemoteInput(summary))
            Volatile.Read(ref _mirror)?.Archive(scope, archiveId, summary);
    }

    // TalkBox calls this for each input before dispatch. The eventual prompt may also
    // contain other users' messages, tool output or system events from the same batch.
    public Task<object?> OnProcessingStartAsync(string userInput)
    {
        var session = InterruptManager.Token;
        var input = userInput.Trim();
        var destination = Volatile.Read(ref _mirror)?.TargetLifetime ?? default;
        var local = Enabled && destination.CanBeCanceled && session.CanBeCanceled && !session.IsCancellationRequested
            && input.Length > 0 && !input.Contains('\0')
            && !input.StartsWith("[System]", StringComparison.OrdinalIgnoreCase)
            && !input.StartsWith("[System:", StringComparison.OrdinalIgnoreCase)
            && !input.Contains("[Plugin Result:", StringComparison.OrdinalIgnoreCase)
            && !input.Contains("[Tool.", StringComparison.OrdinalIgnoreCase)
            && !input.Contains("<|plugin_", StringComparison.OrdinalIgnoreCase);
        Interlocked.Exchange(ref _localTurn, local ? new LocalTurn(session, input, destination) : null);
        return Task.FromResult<object?>(session);
    }

    public Task OnResponseStartAsync(object? context) => OnProcessingCompleteAsync(context);
    public Task OnProcessingErrorAsync(object? context, Exception exception) => OnProcessingCompleteAsync(context);

    public Task OnProcessingCompleteAsync(object? context)
    {
        var turn = Volatile.Read(ref _localTurn);
        if (turn is not null && context is CancellationToken session && turn.Session == session)
            Interlocked.CompareExchange(ref _localTurn, null, turn);
        return Task.CompletedTask;
    }

    public Task<string?> RecallAsync(string scope, string query, CancellationToken cancellationToken)
    {
        // Only a single, unchanged local turn can authorize an auto-intent request.
        // Match before clipping so a combined prompt cannot hide behind a long prefix.
        var turn = Interlocked.Exchange(ref _localTurn, null);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<string?>(cancellationToken);
        if (!Enabled || string.IsNullOrWhiteSpace(query) || ContainsRemoteInput(query))
            return Task.FromResult<string?>(null);
        if (turn is not null && (turn.Session != InterruptManager.Token || turn.Session.IsCancellationRequested
            || turn.Input != query.Trim()))
            turn = null;
        return Volatile.Read(ref _mirror)?.RecallAsync(scope, query, cancellationToken,
            turn?.Destination ?? default, turn is null ? null : ReadMood())
            ?? Task.FromResult<string?>(null);
    }

    private int? ReadMood()
    {
        try
        {
            var host = _host;
            if (host?.Settings?.EnableState == false || host?.MW?.Core?.Save is not { } save)
                return null;
            var feeling = save.Feeling;
            var max = save.FeelingMax;
            if (!double.IsFinite(feeling) || !double.IsFinite(max) || max <= 0)
                return null;
            return (int)Math.Round(Math.Clamp(feeling / max, 0, 1) * 200 - 100);
        }
        catch (InvalidOperationException)
        {
            // The host may already be tearing down the window or replacing the save.
            return null;
        }
    }

    private static bool TryGetEndpoint(string serverUrl, string token, out Uri? endpoint)
    {
        endpoint = null;
        if (serverUrl.Length == 0)
            return true;

        if (token.Length == 0 || token.Any(character => character is <= ' ' or > '~') ||
            !Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            return false;
        }

        endpoint = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        return true;
    }

    public sealed class Settings
    {
        public string ServerUrl { get; set; } = "";
        public string AdapterToken { get; set; } = "";
        public string InstallationId { get; set; } = Guid.NewGuid().ToString("N");
    }
}
