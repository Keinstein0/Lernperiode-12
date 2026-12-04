using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace NodeWrapper;

public enum HeartbeatOutcome
{
    Ok,
    NotFound,
    Unauthorized,
    TransientError
}

/// <summary>
/// Manages the node's lifecycle against the UniSKv2 Router:
/// probes the upstream A2A server's AgentCard, refreshes Router JWKS, registers the node,
/// and sends periodic heartbeats with automatic token rotation and Free/Busy status tracking.
/// </summary>
public sealed class RouterLifecycleClient
{
    private readonly HttpClient _routerHttp;
    private readonly HttpClient _upstreamHttp;
    private readonly JwksVerifier _jwksVerifier;
    private readonly WrapperConfig _config;
    private readonly ILogger<RouterLifecycleClient> _logger;

    private readonly object _stateLock = new();
    private string? _nodeId;
    private string? _currentToken;
    private DateTimeOffset? _tokenExpiresAt;
    private string _upstreamRpcPath = "/";
    private string? _agentCardJson;
    private string? _secret;
    private int _inFlightRequests;

    public RouterLifecycleClient(
        HttpClient routerHttp,
        HttpClient upstreamHttp,
        JwksVerifier jwksVerifier,
        WrapperConfig config,
        ILogger<RouterLifecycleClient> logger)
    {
        _routerHttp = routerHttp;
        _upstreamHttp = upstreamHttp;
        _jwksVerifier = jwksVerifier;
        _config = config;
        _logger = logger;
    }

    public bool IsRegistered
    {
        get { lock (_stateLock) return !string.IsNullOrEmpty(_nodeId) && !string.IsNullOrEmpty(_currentToken); }
    }

    public string? NodeId
    {
        get { lock (_stateLock) return _nodeId; }
    }

    public string? CurrentToken
    {
        get { lock (_stateLock) return _currentToken; }
    }

    public DateTimeOffset? TokenExpiresAt
    {
        get { lock (_stateLock) return _tokenExpiresAt; }
    }

    public string UpstreamRpcPath
    {
        get { lock (_stateLock) return _upstreamRpcPath; }
    }

    public string? CachedAgentCardJson
    {
        get { lock (_stateLock) return _agentCardJson; }
    }

    public int InFlightRequests => Volatile.Read(ref _inFlightRequests);

    // Tasks the upstream reported as submitted/working, with when they were first seen. An async
    // send returns at once, so in-flight requests alone would report Free while the agent works.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _openTasks = new(StringComparer.Ordinal);
    private static readonly TimeSpan MaxTaskTracking = TimeSpan.FromHours(6);

    public int OpenTaskCount => _openTasks.Count;

    public bool IsBusy => InFlightRequests > 0 || OpenTaskCount > 0;

    /// <summary>Called by the proxy for every task it sees in an upstream answer.</summary>
    public void ObserveTask(string taskId, string? state)
    {
        if (IsRunningState(state)) _openTasks.TryAdd(taskId, DateTimeOffset.UtcNow);
        else _openTasks.TryRemove(taskId, out _);
    }

    /// <summary>submitted/working (v0.3) or TASK_STATE_SUBMITTED/WORKING (v1.0) count as busy.</summary>
    internal static bool IsRunningState(string? state)
    {
        var s = (state ?? "").Trim().ToLowerInvariant().Replace("task_state_", "").Replace('_', '-');
        return s is "submitted" or "working";
    }

    /// <summary>Asks the upstream about every open task and forgets the ones that ended (or that it no longer knows).</summary>
    public async Task RefreshOpenTasksAsync(CancellationToken ct = default)
    {
        foreach (var (taskId, since) in _openTasks)
        {
            if (DateTimeOffset.UtcNow - since > MaxTaskTracking)
            {
                _openTasks.TryRemove(taskId, out _);
                continue;
            }

            string? state = null;
            try
            {
                var idJson = JsonSerializer.Serialize(taskId, WrapperJsonContext.Default.String);
                var body = "{\"jsonrpc\":\"2.0\",\"id\":\"busy-check\",\"method\":\"tasks/get\",\"params\":{\"id\":" + idJson + ",\"historyLength\":0}}";
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.UpstreamA2AUrl}{UpstreamRpcPath}")
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                if (UpstreamAuth is { } auth) req.Headers.TryAddWithoutValidation(auth.Name, auth.Value);
                using var resp = await _upstreamHttp.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if (doc.RootElement.TryGetProperty("result", out var result) &&
                        result.TryGetProperty("status", out var status) &&
                        status.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String)
                    {
                        state = st.GetString();
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                continue;   // upstream briefly unreachable: keep the task, ask again next heartbeat
            }

            ObserveTask(taskId, state);   // null (unknown task / error answer) -> forgotten
        }
    }

    private (string Name, string Value)? UpstreamAuth
    {
        get
        {
            var raw = _config.UpstreamAuthHeader;
            var idx = raw?.IndexOf(':') ?? -1;
            return idx > 0 ? (raw![..idx].Trim(), raw[(idx + 1)..].Trim()) : null;
        }
    }

    public int IncrementInFlight() => Interlocked.Increment(ref _inFlightRequests);

    public int DecrementInFlight() => Interlocked.Decrement(ref _inFlightRequests);

    public async Task<JsonElement> ProbeUpstreamAgentCardAsync(CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + _config.UpstreamReadyTimeout;
        var delay = TimeSpan.FromMilliseconds(150);
        Exception? lastError = null;

        var candidatePaths = new[] { "/.well-known/agent-card.json", "/.well-known/agent.json" };

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            foreach (var path in candidatePaths)
            {
                try
                {
                    using var resp = await _upstreamHttp.GetAsync($"{_config.UpstreamA2AUrl}{path}", ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        var rawJson = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(rawJson);
                        var rawCard = doc.RootElement.Clone();

                        var detectedRpcPath = ResolveUpstreamRpcPath(rawCard, _config.UpstreamRpcPathOverride);
                        var finalCard = NormalizeAgentCard(rawCard, _config.NodePublicUrl, _config.RewriteAgentCardUrl);
                        var finalCardJson = JsonSerializer.Serialize(finalCard, WrapperJsonContext.Default.JsonElement);

                        lock (_stateLock)
                        {
                            _upstreamRpcPath = detectedRpcPath;
                            _agentCardJson = finalCardJson;
                        }

                        _logger.LogInformation(
                            "Discovered upstream AgentCard at {Path}; forwarding JSON-RPC to upstream path {RpcPath}",
                            path, detectedRpcPath);
                        return finalCard;
                    }

                    if (resp.StatusCode != HttpStatusCode.NotFound)
                    {
                        lastError = new HttpRequestException($"Upstream returned HTTP {(int)resp.StatusCode} for {path}");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"Timed out waiting for upstream A2A AgentCard at {_config.UpstreamA2AUrl}",
                    lastError);
            }

            await Task.Delay(delay, ct);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 1.5, 1500));
        }
    }

    /// <summary>
    /// Registers with the router. A node that knows its secret (saved from its first registration)
    /// re-registers under its id instead; if the secret is rejected (the node was deleted), it
    /// registers as a new node.
    /// </summary>
    public async Task<RegisterNodeResponse> RegisterAsync(JsonElement agentCard, CancellationToken ct = default)
    {
        string? nodeId, secret;
        lock (_stateLock)
        {
            nodeId = _nodeId ?? _config.NodeId;
            secret = _secret;
        }

        if (nodeId is not null && secret is not null)
        {
            try
            {
                return await SendRegistrationAsync(agentCard, nodeId, secret, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Router rejected the saved secret for node '{NodeId}' (deleted?); registering as a new node.", nodeId);
                lock (_stateLock)
                {
                    _secret = null;
                    _nodeId = null;
                }
            }
        }

        return await SendRegistrationAsync(agentCard, _config.NodeId, null, ct);
    }

    private async Task<RegisterNodeResponse> SendRegistrationAsync(JsonElement agentCard, string? nodeId, string? secret, CancellationToken ct)
    {
        var payload = new RegisterNodeRequest(
            nodeId,
            _config.NodePublicUrl,
            _config.Capabilities,
            _config.WorkspaceModes,
            agentCard,
            secret);

        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, WrapperJsonContext.Default.RegisterNodeRequest);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.RouterUrl}/nodes/register")
        {
            Content = new ByteArrayContent(bodyBytes)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        if (!string.IsNullOrWhiteSpace(_config.RegistrationToken))
        {
            req.Headers.Add("X-Registration-Token", _config.RegistrationToken);
        }

        using var resp = await _routerHttp.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(ct);
            throw new HttpRequestException(
                $"Router registration failed with HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}): {errBody}",
                null,
                resp.StatusCode);
        }

        var respBytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var result = JsonSerializer.Deserialize(respBytes, WrapperJsonContext.Default.RegisterNodeResponse)
            ?? throw new InvalidOperationException("Router returned empty registration response.");

        lock (_stateLock)
        {
            _nodeId = result.NodeId;
            _currentToken = result.Token;
            _tokenExpiresAt = result.ExpiresAt;
            _secret = result.Secret ?? secret;
        }

        SaveState();
        _logger.LogInformation(
            "{Action} node '{NodeId}' with router {RouterUrl} (token expires {ExpiresAt:O})",
            secret is null ? "Registered" : "Re-registered", result.NodeId, _config.RouterUrl, result.ExpiresAt);

        return result;
    }

    public async Task<HeartbeatOutcome> SendHeartbeatOnceAsync(CancellationToken ct = default)
    {
        string? nodeId;
        string? token;
        lock (_stateLock)
        {
            nodeId = _nodeId;
            token = _currentToken;
        }

        if (string.IsNullOrEmpty(nodeId) || string.IsNullOrEmpty(token))
        {
            return HeartbeatOutcome.TransientError;
        }

        if (OpenTaskCount > 0)
        {
            await RefreshOpenTasksAsync(ct);
        }

        // Matches newrouter.models.NodeStatus: 0 = Free, 1 = Busy
        var status = IsBusy ? 1 : 0;
        var payload = new HeartbeatRequest(nodeId, status);
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(payload, WrapperJsonContext.Default.HeartbeatRequest);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{_config.RouterUrl}/nodes/heartbeat")
            {
                Content = new ByteArrayContent(bodyBytes)
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await _routerHttp.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                _logger.LogWarning("Router returned 404 for node '{NodeId}' heartbeat (node evicted).", nodeId);
                return HeartbeatOutcome.NotFound;
            }

            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Router rejected heartbeat token for node '{NodeId}' with 401.", nodeId);
                return HeartbeatOutcome.Unauthorized;
            }

            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Router returned HTTP {StatusCode} for heartbeat.", (int)resp.StatusCode);
                return HeartbeatOutcome.TransientError;
            }

            var respBytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var hb = JsonSerializer.Deserialize(respBytes, WrapperJsonContext.Default.HeartbeatResponse);
            if (hb is not null && !string.IsNullOrWhiteSpace(hb.Token))
            {
                lock (_stateLock)
                {
                    _currentToken = hb.Token;
                    _tokenExpiresAt = hb.ExpiresAt;
                }

                SaveState();
            }

            return HeartbeatOutcome.Ok;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Transient error sending heartbeat to {RouterUrl}.", _config.RouterUrl);
            return HeartbeatOutcome.TransientError;
        }
    }

    /// <summary>The router no longer accepts this node's token: stop serving (503) until re-registered.</summary>
    public void MarkUnregistered()
    {
        lock (_stateLock) _currentToken = null;
    }

    /// <summary>Registers again with the agent card found at start (with the secret, see <see cref="RegisterAsync"/>).</summary>
    public async Task ReRegisterAsync(CancellationToken ct = default)
    {
        var cardJson = CachedAgentCardJson ?? throw new InvalidOperationException("No agent card yet; InitializeAsync has not run.");
        using var doc = JsonDocument.Parse(cardJson);
        await RegisterAsync(doc.RootElement.Clone(), ct);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var card = await ProbeUpstreamAgentCardAsync(ct);
        await _jwksVerifier.RefreshAsync(ct);

        // After a restart: carry on with the saved token if the router still accepts it.
        if (LoadState() && CurrentToken is not null)
        {
            var outcome = await SendHeartbeatOnceAsync(ct);
            if (outcome is HeartbeatOutcome.Ok or HeartbeatOutcome.TransientError)
            {
                _logger.LogInformation("Resumed node '{NodeId}' with the saved router token.", NodeId);
                return;
            }

            lock (_stateLock) _currentToken = null;   // 401/404: re-register (with the secret)
        }

        await RegisterAsync(card, ct);
    }

    /// <summary>
    /// Restores node id, token and secret from STATE_FILE when they belong to this router and node.
    /// Without a configured NODE_ID, the id the router assigned earlier is reused, so a restart
    /// doesn't leave an orphaned node behind.
    /// </summary>
    internal bool LoadState()
    {
        if (_config.StateFile is null || !File.Exists(_config.StateFile)) return false;
        try
        {
            var state = JsonSerializer.Deserialize(File.ReadAllBytes(_config.StateFile), WrapperJsonContext.Default.WrapperState);
            if (state is null ||
                !string.Equals(state.RouterUrl, _config.RouterUrl, StringComparison.Ordinal) ||
                (_config.NodeId is not null && !string.Equals(state.NodeId, _config.NodeId, StringComparison.Ordinal)))
            {
                return false;
            }

            lock (_stateLock)
            {
                _nodeId = state.NodeId;
                _currentToken = state.Token;
                _tokenExpiresAt = state.ExpiresAt;
                _secret = state.Secret;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Ignoring unreadable state file {StateFile}.", _config.StateFile);
            return false;
        }
    }

    private void SaveState()
    {
        if (_config.StateFile is null) return;
        WrapperState state;
        lock (_stateLock)
        {
            if (_nodeId is null) return;
            state = new WrapperState(_config.RouterUrl, _nodeId, _currentToken, _tokenExpiresAt, _secret);
        }

        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(_config.StateFile));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _config.StateFile + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;   // holds the secret
            }

            using (var fs = new FileStream(tmp, options))
            {
                JsonSerializer.Serialize(fs, state, WrapperJsonContext.Default.WrapperState);
            }

            File.Move(tmp, _config.StateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write state file {StateFile}; a restart will need a new registration.", _config.StateFile);
        }
    }

    internal static string ResolveUpstreamRpcPath(JsonElement agentCard, string? explicitOverride)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            var trimmed = explicitOverride.Trim();
            return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        }

        if (agentCard.ValueKind == JsonValueKind.Object)
        {
            string? urlStr = null;
            if (agentCard.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                urlStr = urlProp.GetString();
            }
            else if (agentCard.TryGetProperty("supportedInterfaces", out var ifaces) &&
                     ifaces.ValueKind == JsonValueKind.Array &&
                     ifaces.GetArrayLength() > 0 &&
                     ifaces[0].ValueKind == JsonValueKind.Object &&
                     ifaces[0].TryGetProperty("url", out var ifaceUrl) &&
                     ifaceUrl.ValueKind == JsonValueKind.String)
            {
                urlStr = ifaceUrl.GetString();
            }

            if (!string.IsNullOrWhiteSpace(urlStr) &&
                Uri.TryCreate(urlStr, UriKind.Absolute, out var uri))
            {
                var path = uri.AbsolutePath;
                if (!string.IsNullOrEmpty(path) && path != "/")
                {
                    return path.TrimEnd('/');
                }
            }
        }

        return "/";
    }

    /// <summary>
    /// Normalizes v0.3 or minimal third-party AgentCards so they satisfy A2A v1.0 strict
    /// deserialization (e.g. required skill tags, supportedInterfaces, defaultInput/OutputModes)
    /// and optionally rewrites the advertised URL to the wrapper's public URL.
    /// </summary>
    internal static JsonElement NormalizeAgentCard(JsonElement agentCard, string publicUrl, bool rewriteUrl)
    {
        if (agentCard.ValueKind != JsonValueKind.Object)
        {
            return agentCard;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();

            bool hasName = false, hasDescription = false, hasVersion = false,
                 hasCapabilities = false, hasSkills = false, hasSupportedInterfaces = false,
                 hasDefaultInputModes = false, hasDefaultOutputModes = false, hasUrl = false;

            foreach (var prop in agentCard.EnumerateObject())
            {
                switch (prop.Name)
                {
                    case "name":
                        hasName = true;
                        prop.WriteTo(writer);
                        break;
                    case "description":
                        hasDescription = true;
                        prop.WriteTo(writer);
                        break;
                    case "version":
                        hasVersion = true;
                        prop.WriteTo(writer);
                        break;
                    case "capabilities":
                        hasCapabilities = true;
                        prop.WriteTo(writer);
                        break;
                    case "defaultInputModes":
                        hasDefaultInputModes = true;
                        prop.WriteTo(writer);
                        break;
                    case "defaultOutputModes":
                        hasDefaultOutputModes = true;
                        prop.WriteTo(writer);
                        break;
                    case "url":
                        hasUrl = true;
                        if (rewriteUrl)
                            writer.WriteString("url", publicUrl);
                        else
                            prop.WriteTo(writer);
                        break;
                    case "supportedInterfaces":
                        hasSupportedInterfaces = true;
                        if (rewriteUrl && prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            WriteRewrittenInterfaces(writer, prop.Value, publicUrl);
                        }
                        else
                        {
                            prop.WriteTo(writer);
                        }
                        break;
                    case "skills":
                        hasSkills = true;
                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            WriteNormalizedSkills(writer, prop.Value);
                        }
                        else
                        {
                            prop.WriteTo(writer);
                        }
                        break;
                    default:
                        prop.WriteTo(writer);
                        break;
                }
            }

            if (!hasName) writer.WriteString("name", "a2a-agent");
            if (!hasDescription) writer.WriteString("description", "");
            if (!hasVersion) writer.WriteString("version", "1.0.0");
            if (!hasUrl && rewriteUrl) writer.WriteString("url", publicUrl);

            if (!hasCapabilities)
            {
                writer.WritePropertyName("capabilities");
                writer.WriteStartObject();
                writer.WriteEndObject();
            }

            if (!hasDefaultInputModes)
            {
                writer.WritePropertyName("defaultInputModes");
                writer.WriteStartArray();
                writer.WriteStringValue("text/plain");
                writer.WriteEndArray();
            }

            if (!hasDefaultOutputModes)
            {
                writer.WritePropertyName("defaultOutputModes");
                writer.WriteStartArray();
                writer.WriteStringValue("text/plain");
                writer.WriteEndArray();
            }

            if (!hasSkills)
            {
                writer.WritePropertyName("skills");
                writer.WriteStartArray();
                writer.WriteEndArray();
            }

            if (!hasSupportedInterfaces)
            {
                writer.WritePropertyName("supportedInterfaces");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WriteString("url", publicUrl);
                writer.WriteString("protocolBinding", "JSONRPC");
                writer.WriteString("protocolVersion", "1.0");
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private static void WriteRewrittenInterfaces(Utf8JsonWriter writer, JsonElement interfaces, string publicUrl)
    {
        writer.WritePropertyName("supportedInterfaces");
        writer.WriteStartArray();
        foreach (var item in interfaces.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                item.WriteTo(writer);
                continue;
            }

            writer.WriteStartObject();
            bool wroteUrl = false, wroteBinding = false, wroteVersion = false;
            foreach (var p in item.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "url":
                        writer.WriteString("url", publicUrl);
                        wroteUrl = true;
                        break;
                    case "protocolBinding":
                        wroteBinding = true;
                        p.WriteTo(writer);
                        break;
                    case "protocolVersion":
                        wroteVersion = true;
                        p.WriteTo(writer);
                        break;
                    default:
                        p.WriteTo(writer);
                        break;
                }
            }
            if (!wroteUrl) writer.WriteString("url", publicUrl);
            if (!wroteBinding) writer.WriteString("protocolBinding", "JSONRPC");
            if (!wroteVersion) writer.WriteString("protocolVersion", "1.0");
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteNormalizedSkills(Utf8JsonWriter writer, JsonElement skills)
    {
        writer.WritePropertyName("skills");
        writer.WriteStartArray();
        var idx = 0;
        foreach (var skill in skills.EnumerateArray())
        {
            idx++;
            if (skill.ValueKind != JsonValueKind.Object)
            {
                skill.WriteTo(writer);
                continue;
            }

            writer.WriteStartObject();
            bool hasId = false, hasName = false, hasDescription = false, hasTags = false;
            foreach (var p in skill.EnumerateObject())
            {
                switch (p.Name)
                {
                    case "id": hasId = true; break;
                    case "name": hasName = true; break;
                    case "description": hasDescription = true; break;
                    case "tags": hasTags = true; break;
                }
                p.WriteTo(writer);
            }

            if (!hasId) writer.WriteString("id", $"skill-{idx}");
            if (!hasName) writer.WriteString("name", $"Skill {idx}");
            if (!hasDescription) writer.WriteString("description", "");
            if (!hasTags)
            {
                writer.WritePropertyName("tags");
                writer.WriteStartArray();
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}

public sealed class RouterLifecycleHostedService : BackgroundService
{
    /// <summary>Worth retrying: no answer at all, a 5xx/408/429, or an upstream that isn't ready yet.</summary>
    internal static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } code } => (int)code >= 500 || code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        TimeoutException or TaskCanceledException or IOException => true,
        _ => false
    };

    private readonly RouterLifecycleClient _lifecycle;
    private readonly WrapperConfig _config;
    private readonly ILogger<RouterLifecycleHostedService> _logger;

    private readonly IHostApplicationLifetime _lifetime;

    public RouterLifecycleHostedService(
        RouterLifecycleClient lifecycle,
        WrapperConfig config,
        ILogger<RouterLifecycleHostedService> logger,
        IHostApplicationLifetime lifetime)
    {
        _lifecycle = lifecycle;
        _config = config;
        _logger = logger;
        _lifetime = lifetime;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The router (or the upstream agent) may not be up yet: retry with backoff. Only a
        // configuration problem the router answers with (wrong registration token, refused
        // hostUrl, node id taken) stops the wrapper.
        var delay = _config.StartRetryDelay;
        while (true)
        {
            try
            {
                await _lifecycle.InitializeAsync(stoppingToken);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _logger.LogWarning("Start failed ({Reason}); retrying in {Delay:0.#} s.", ex.Message, delay.TotalSeconds);
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Could not register with the router; stopping.");
                Environment.ExitCode = 1;
                _lifetime.StopApplication();
                return;
            }
        }

        using var timer = new PeriodicTimer(_config.HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (_lifecycle.IsRegistered)
            {
                var outcome = await _lifecycle.SendHeartbeatOnceAsync(stoppingToken);
                if (outcome is not (HeartbeatOutcome.NotFound or HeartbeatOutcome.Unauthorized))
                {
                    continue;
                }

                // 401: the router no longer accepts the token (new router key, token replaced).
                // 404: the router forgot the node (evicted, router database lost).
                // Either way: stop serving, and register again with the secret.
                _logger.LogWarning("Router answered {Outcome} to the heartbeat; re-registering.", outcome);
                _lifecycle.MarkUnregistered();
            }

            try
            {
                await _lifecycle.ReRegisterAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (IsTransient(ex))
            {
                _logger.LogWarning("Re-registration failed ({Reason}); retrying with the next heartbeat.", ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "The router refused the re-registration; stopping.");
                Environment.ExitCode = 1;
                _lifetime.StopApplication();
                return;
            }
        }
    }
}
