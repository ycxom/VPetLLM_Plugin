using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EngramMemoryPlugin.Storage;

internal sealed class EngramMirror : IDisposable
{
    private const int Pending = 0;
    private const int Acknowledged = 1;
    private const int Rejected = 2;
    private const int RecallLimit = 5;
    private const int RecallChars = 1500;
    private const int HostRecallChars = 2000;
    private const int SocialTimeoutMs = 450;
    private const int CombinedTimeoutMs = 650;

    private readonly string _connectionString;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HttpClient _http;
    private Target? _target;
    private bool _disposed;

    public string? TargetKey
    {
        get
        {
            lock (_gate)
                return _target?.Key;
        }
    }

    public CancellationToken TargetLifetime
    {
        get
        {
            lock (_gate)
                return _target?.Lifetime.Token ?? default;
        }
    }

    public string? ConversationId(string scope) => CurrentTarget()?.ConversationId(scope);

    public EngramMirror(string dbPath, Action<string> log)
    {
        _log = log;
        var fullPath = Path.GetFullPath(dbPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false,
            DefaultTimeout = 2,
        }.ToString();

        using (var connection = OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS engram_outbox (
                    sequence INTEGER PRIMARY KEY,
                    dedupe_key TEXT NOT NULL UNIQUE,
                    endpoint TEXT NOT NULL,
                    installation TEXT NOT NULL,
                    scope TEXT NOT NULL,
                    summary TEXT,
                    state INTEGER NOT NULL DEFAULT 0,
                    rejected_status INTEGER
                );
                CREATE INDEX IF NOT EXISTS engram_outbox_pending
                ON engram_outbox (endpoint, installation, state, sequence);
                """;
            command.ExecuteNonQuery();
        }

        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
            MaxResponseContentBufferSize = 256 * 1024,
        };
        _ = Task.Run(RunAsync);
    }

    public void Configure(Uri? endpoint, string token, string installationId)
    {
        var baseAddress = endpoint is null ? null : NormalizeEndpoint(endpoint);
        if (baseAddress is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(installationId);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (baseAddress is null && _target is null)
                return;
            if (_target is { } current && current.Endpoint.AbsoluteUri == baseAddress?.AbsoluteUri &&
                current.Token == token && current.Installation == installationId)
                return;

            var previous = _target;
            _target = baseAddress is null ? null : new Target(baseAddress, token, installationId);
            if (previous is not null)
            {
                previous.Lifetime.Cancel();
                previous.Lifetime.Dispose();
            }
            Wake();
        }
    }

    public void Archive(string scope, string archiveId, string summary)
    {
        if (string.IsNullOrWhiteSpace(summary))
            return;
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveId);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_target is not { } target)
                return;

            var remoteScope = target.ConversationId(scope);
            var dedupeKey = "vpetllm/" + Digest(remoteScope, archiveId);
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO engram_outbox (dedupe_key, endpoint, installation, scope, summary)
                VALUES ($key, $endpoint, $installation, $scope, $summary)
                ON CONFLICT (dedupe_key) DO NOTHING;
                """;
            command.Parameters.AddWithValue("$key", dedupeKey);
            command.Parameters.AddWithValue("$endpoint", target.Endpoint.AbsoluteUri);
            command.Parameters.AddWithValue("$installation", target.Installation);
            command.Parameters.AddWithValue("$scope", remoteScope);
            command.Parameters.AddWithValue("$summary", summary);
            if (command.ExecuteNonQuery() != 0)
                Wake();
        }
    }

    public async Task<string?> RecallAsync(string scope, string query, CancellationToken cancellationToken,
        CancellationToken socialDestination = default, int? mood = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(query))
            return null;

        var target = CurrentTarget();
        if (target is null)
            return null;
        using var requestLifetime = LinkTarget(target, cancellationToken);
        if (requestLifetime is null)
            return null;

        var wireScope = ToWireScope(target.ConversationId(scope));
        var original = query.Trim();
        query = ClipScalars(original.Replace("\0", "", StringComparison.Ordinal).Trim(), 1024);
        if (query.Length == 0)
            return null;
        // A shortened command or a new destination could change the user's intent.
        var social = socialDestination.CanBeCanceled && socialDestination == TargetLifetime && query == original;

        // The host drops the entire result after 800 ms. Run both requests in parallel,
        // keeping the original search deadline unless we have social data to return.
        var start = Environment.TickCount64;
        using var searchLifetime = social ? CancellationTokenSource.CreateLinkedTokenSource(requestLifetime.Token) : null;
        var search = SearchAsync(target, wireScope, query, searchLifetime?.Token ?? requestLifetime.Token);
        string? context = null;
        if (searchLifetime is not null)
        {
            using var socialLifetime = CancellationTokenSource.CreateLinkedTokenSource(requestLifetime.Token);
            socialLifetime.CancelAfter(SocialTimeoutMs);
            context = await SocialAsync(target, wireScope, query, mood, socialLifetime.Token).ConfigureAwait(false);
            if (context is not null)
                searchLifetime.CancelAfter((int)Math.Max(0, CombinedTimeoutMs - (Environment.TickCount64 - start)));
        }

        var memory = await search.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (requestLifetime.IsCancellationRequested)
            return null;
        if (context is null)
            return memory;

        // Keep evidence and its attribution intact. The host quotes the entire result
        // as untrusted JSON and caps it in UTF-16 code units.
        var remaining = HostRecallChars - context.Length - 1;
        return memory is null || remaining <= 0 ? context : context + "\n" + ClipUtf16(memory, remaining);
    }

    private async Task<string?> SearchAsync(Target target, object scope, string query, CancellationToken token)
    {
        try
        {
            // Engram's recall route filters out the facts created by memorize.
            using var response = await PostAsync(target.Endpoint, target.Token, "search", new
            {
                scope,
                query,
                compact = true,
                summary_limit = RecallLimit,
                summary_max_chars = RecallChars,
                source_limit = RecallLimit,
                source_max_chars = RecallChars,
            }, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("ranked", out var ranked) || ranked.ValueKind != JsonValueKind.Array)
                return null;

            var snippets = new List<string>(RecallLimit);
            foreach (var hit in ranked.EnumerateArray())
            {
                if (hit.ValueKind == JsonValueKind.Object && hit.TryGetProperty("summary", out var match) &&
                    match.ValueKind == JsonValueKind.Object && match.TryGetProperty("snippet", out var snippet) &&
                    snippet.ValueKind == JsonValueKind.String && snippet.GetString()?.Trim() is { Length: > 0 } text)
                {
                    snippets.Add(text);
                    if (snippets.Count == RecallLimit)
                        break;
                }
            }

            return snippets.Count > 0 ? ClipScalars(string.Join("\n", snippets), RecallChars) : null;
        }
        catch (Exception ex) when (IsRequestFailure(ex) || ex is InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> SocialAsync(Target target, object scope, string query, int? mood, CancellationToken token)
    {
        try
        {
            object body = mood.HasValue ? new { scope, query, mood = mood.Value } : new { scope, query };
            using var response = await PostAsync(target.Endpoint, target.Token, "social", body, token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                return null;

            using var json = await ReadJsonAsync(response, token).ConfigureAwait(false);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("mode", out var mode) ||
                mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("context" or "gossip" or "report") ||
                !root.TryGetProperty("context", out var value) || value.ValueKind != JsonValueKind.String)
                return null;

            return value.GetString()?.Trim() is { Length: > 0 and <= HostRecallChars } text ? text : null;
        }
        catch (Exception ex) when (IsRequestFailure(ex) || ex is InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<bool> TestConnectionAsync(Uri endpoint, string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidToken(token))
            return false;

        try
        {
            using var response = await PostAsync(NormalizeEndpoint(endpoint), token, "stats",
                new { scope = ToWireScope("connection-test") }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return false;

            using var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            return TryReadNumber(json.RootElement, "memories", out var memories) && memories >= 0;
        }
        catch (Exception ex) when (ex is ArgumentException || IsRequestFailure(ex))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private async Task RunAsync()
    {
        var shutdown = _shutdown.Token;
        Target? lastTarget = null;
        var retrySeconds = 0;
        var retryAt = 0L;

        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var target = CurrentTarget();
                if (!ReferenceEquals(lastTarget, target))
                {
                    lastTarget = target;
                    retrySeconds = 0;
                    retryAt = 0;
                }

                if (target is null)
                {
                    await _wake.WaitAsync(shutdown).ConfigureAwait(false);
                    continue;
                }

                var remaining = retryAt - Environment.TickCount64;
                if (remaining > 0)
                {
                    await _wake.WaitAsync(TimeSpan.FromMilliseconds(remaining), shutdown).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    var item = ReadPending(target);
                    if (item is null)
                    {
                        await _wake.WaitAsync(shutdown).ConfigureAwait(false);
                        continue;
                    }

                    using var requestLifetime = LinkTarget(target, shutdown);
                    if (requestLifetime is null)
                        continue;

                    using var response = await PostAsync(target.Endpoint, target.Token, "memorize", new
                    {
                        scope = ToWireScope(item.Scope),
                        content = item.Summary,
                        mem_type = "episodic",
                        dedupe_key = item.Key,
                    }, requestLifetime.Token).ConfigureAwait(false);
                    requestLifetime.Token.ThrowIfCancellationRequested();

                    if (response.IsSuccessStatusCode)
                    {
                        using var json = await ReadJsonAsync(response, requestLifetime.Token).ConfigureAwait(false);
                        if (!TryReadNumber(json.RootElement, "id", out var id) || id <= 0)
                            throw new JsonException("Missing Engram memory ID.");
                        Finish(item, Acknowledged, null);
                    }
                    else if (await IsPermanentRejectionAsync(response, requestLifetime.Token).ConfigureAwait(false))
                    {
                        Finish(item, Rejected, (int)response.StatusCode);
                        _log($"Engram declined a queued summary (HTTP {(int)response.StatusCode}).");
                    }
                    else
                    {
                        retrySeconds = NextRetry(retrySeconds);
                        retryAt = Environment.TickCount64 + retrySeconds * 1000L;
                        continue;
                    }

                    retrySeconds = 0;
                    retryAt = 0;
                }
                catch (Exception ex) when (ex is SqliteException || IsRequestFailure(ex))
                {
                    if (shutdown.IsCancellationRequested || !ReferenceEquals(target, CurrentTarget()))
                        continue;
                    retrySeconds = NextRetry(retrySeconds);
                    retryAt = Environment.TickCount64 + retrySeconds * 1000L;
                    if (ex is SqliteException && retrySeconds == 1)
                        _log("Engram queue could not be accessed. It will be retried.");
                }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _wake.Dispose();
                _shutdown.Dispose();
            }
        }
    }

    private Target? CurrentTarget()
    {
        lock (_gate)
            return !_disposed && _target is { } target && ValidToken(target.Token) ? target : null;
    }

    private CancellationTokenSource? LinkTarget(Target target, CancellationToken other)
    {
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_target, target))
                return null;
            return CancellationTokenSource.CreateLinkedTokenSource(other, target.Lifetime.Token);
        }
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
    }

    private OutboxItem? ReadPending(Target target)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT dedupe_key, scope, summary FROM engram_outbox
            WHERE endpoint = $endpoint AND installation = $installation AND state = $state
            ORDER BY sequence LIMIT 1;
            """;
        command.Parameters.AddWithValue("$endpoint", target.Endpoint.AbsoluteUri);
        command.Parameters.AddWithValue("$installation", target.Installation);
        command.Parameters.AddWithValue("$state", Pending);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new OutboxItem(reader.GetString(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    private void Finish(OutboxItem item, int state, int? status)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE engram_outbox
            SET state = $state, rejected_status = $status,
                summary = CASE WHEN $state = $acknowledged THEN NULL ELSE summary END
            WHERE dedupe_key = $key AND state = $pending;
            """;
        command.Parameters.AddWithValue("$key", item.Key);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$status", status.HasValue ? status.Value : DBNull.Value);
        command.Parameters.AddWithValue("$acknowledged", Acknowledged);
        command.Parameters.AddWithValue("$pending", Pending);
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous=FULL;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private async Task<HttpResponseMessage> PostAsync<T>(Uri endpoint, string token, string route, T body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "astrbot/" + route));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(body);
        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsPermanentRejectionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Headers.RetryAfter is not null)
            return false;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.RequestEntityTooLarge)
            return true;
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity))
            return false;

        using var json = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        return json.RootElement.ValueKind == JsonValueKind.Object &&
               json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
               error.ValueEquals("content must contain 1–configured limit characters and no NUL");
    }

    private static bool TryReadNumber(JsonElement root, string name, out long number)
    {
        number = 0;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }

    private static Uri NormalizeEndpoint(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Engram requires an HTTP(S) base URL without credentials, query or fragment.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/", UriKind.Absolute);
    }

    private static object ToWireScope(string scope) => new
    {
        adapter = "vpetllm",
        conversation = scope,
        persona = "overflow-summary",
        sender = "local-user",
    };

    private static string Digest(params string[] fields) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields))).ToLowerInvariant();

    private static string ClipUtf16(string text, int budget) => text.Length <= budget ? text
        : text[..(char.IsHighSurrogate(text[budget - 1]) ? budget - 1 : budget)];

    private static string ClipScalars(string text, int budget)
    {
        var offset = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (budget-- == 0)
                return text[..offset];
            offset += rune.Utf16SequenceLength;
        }
        return text;
    }

    private static bool ValidToken(string? token) => !string.IsNullOrEmpty(token) && token.All(ch => ch is >= '!' and <= '~');

    private static bool IsRequestFailure(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or JsonException or ObjectDisposedException;

    private static int NextRetry(int previous) => previous == 0 ? 1 : Math.Min(60, previous * 2);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _shutdown.Cancel();
            if (_target is { } target)
            {
                target.Lifetime.Cancel();
                target.Lifetime.Dispose();
                _target = null;
            }
        }
        _http.Dispose();
    }

    private sealed class Target(Uri endpoint, string token, string installation)
    {
        public Uri Endpoint { get; } = endpoint;
        public string Token { get; } = token;
        public string Installation { get; } = installation;
        public string Key { get; } = Digest(endpoint.AbsoluteUri, installation);
        public string ConversationId(string scope) => Digest(Endpoint.AbsoluteUri, Installation, scope);
        public CancellationTokenSource Lifetime { get; } = new();
    }

    private sealed record OutboxItem(string Key, string Scope, string Summary);
}
