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
                        var finalCard = _config.RewriteAgentCardUrl
                            ? RewriteCardUrl(rawCard, _config.NodePublicUrl)
                            : rawCard;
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

    public async Task<RegisterNodeResponse> RegisterAsync(JsonElement agentCard, CancellationToken ct = default)
    {
        var payload = new RegisterNodeRequest(
            _config.NodeId,
            _config.NodePublicUrl,
            _config.Capabilities,
            _config.WorkspaceModes,
            agentCard);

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
        resp.EnsureSuccessStatusCode();

        var respBytes = await resp.Content.ReadAsByteArrayAsync(ct);
        var result = JsonSerializer.Deserialize(respBytes, WrapperJsonContext.Default.RegisterNodeResponse)
            ?? throw new InvalidOperationException("Router returned empty registration response.");

        lock (_stateLock)
        {
            _nodeId = result.NodeId;
            _currentToken = result.Token;
            _tokenExpiresAt = result.ExpiresAt;
        }

        _logger.LogInformation(
            "Registered node '{NodeId}' with router {RouterUrl} (token expires {ExpiresAt:O})",
            result.NodeId, _config.RouterUrl, result.ExpiresAt);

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

        // Matches newrouter.models.NodeStatus: 0 = Free, 1 = Busy
        var status = InFlightRequests > 0 ? 1 : 0;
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

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var card = await ProbeUpstreamAgentCardAsync(ct);
        await _jwksVerifier.RefreshAsync(ct);
        await RegisterAsync(card, ct);
    }

    internal static string ResolveUpstreamRpcPath(JsonElement agentCard, string? explicitOverride)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            var trimmed = explicitOverride.Trim();
            return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        }

        if (agentCard.ValueKind == JsonValueKind.Object &&
            agentCard.TryGetProperty("url", out var urlProp) &&
            urlProp.ValueKind == JsonValueKind.String)
        {
            var urlStr = urlProp.GetString();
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

    internal static JsonElement RewriteCardUrl(JsonElement agentCard, string publicUrl)
    {
        if (agentCard.ValueKind != JsonValueKind.Object)
        {
            return agentCard;
        }

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            var wroteUrl = false;
            foreach (var prop in agentCard.EnumerateObject())
            {
                if (string.Equals(prop.Name, "url", StringComparison.Ordinal))
                {
                    writer.WriteString("url", publicUrl);
                    wroteUrl = true;
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            if (!wroteUrl)
            {
                writer.WriteString("url", publicUrl);
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}

public sealed class RouterLifecycleHostedService : BackgroundService
{
    private readonly RouterLifecycleClient _lifecycle;
    private readonly WrapperConfig _config;
    private readonly ILogger<RouterLifecycleHostedService> _logger;

    public RouterLifecycleHostedService(
        RouterLifecycleClient lifecycle,
        WrapperConfig config,
        ILogger<RouterLifecycleHostedService> logger)
    {
        _lifecycle = lifecycle;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _lifecycle.InitializeAsync(stoppingToken);

        using var timer = new PeriodicTimer(_config.HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var outcome = await _lifecycle.SendHeartbeatOnceAsync(stoppingToken);
            if (outcome == HeartbeatOutcome.NotFound)
            {
                _logger.LogWarning("Stopping heartbeat loop because node was evicted by router.");
                break;
            }
        }
    }
}
