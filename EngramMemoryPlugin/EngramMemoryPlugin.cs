using EngramMemoryPlugin.Storage;
using System.IO;
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Infrastructure.Configuration;
using Host = VPetLLM.VPetLLM;

namespace EngramMemoryPlugin;

public sealed partial class EngramMemoryPlugin : IMemoryMirrorPlugin, IPluginWithData, IPluginTab, ILocalizedDescription
{
    private const string ConfigurationName = nameof(EngramMemoryPlugin);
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
        _host = null;
    }

    public void Archive(string scope, string archiveId, string summary) =>
        Volatile.Read(ref _mirror)?.Archive(scope, archiveId, summary);

    public Task<string?> RecallAsync(string scope, string query, CancellationToken cancellationToken) =>
        Volatile.Read(ref _mirror)?.RecallAsync(scope, query, cancellationToken) ?? Task.FromResult<string?>(null);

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
