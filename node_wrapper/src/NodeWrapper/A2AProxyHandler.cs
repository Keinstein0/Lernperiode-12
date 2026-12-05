using System.Net.Http.Headers;
using System.Text.Json;

namespace NodeWrapper;

/// <summary>
/// Inbound HTTP reverse proxy facing the UniSKv2 Router.
/// Verifies Router-issued ES256 invoke JWTs, strips Router auth, injects optional upstream auth,
/// routes "/" to the upstream's advertised A2A RPC path, and streams SSE without buffering.
/// </summary>
public sealed class A2AProxyHandler
{
    private static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailers",
        "Transfer-Encoding",
        "Upgrade",
        "Host",
        "Authorization"
    };

    private readonly HttpClient _upstreamHttp;
    private readonly JwksVerifier _jwksVerifier;
    private readonly RouterLifecycleClient _lifecycle;
    private readonly WrapperConfig _config;
    private readonly (string Name, string Value)? _upstreamAuthHeader;

    public A2AProxyHandler(
        HttpClient upstreamHttp,
        JwksVerifier jwksVerifier,
        RouterLifecycleClient lifecycle,
        WrapperConfig config)
    {
        _upstreamHttp = upstreamHttp;
        _jwksVerifier = jwksVerifier;
        _lifecycle = lifecycle;
        _config = config;
        _upstreamAuthHeader = ParseHeader(config.UpstreamAuthHeader);
    }

    public async Task HandleHealthAsync(HttpContext ctx)
    {
        var ready = _lifecycle.IsRegistered;
        ctx.Response.StatusCode = ready ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
        ctx.Response.ContentType = "application/json";
        var payload = new HealthResponse(
            ready ? "ok" : "initializing",
            ready,
            _lifecycle.NodeId,
            _lifecycle.InFlightRequests);
        await JsonSerializer.SerializeAsync(ctx.Response.Body, payload, WrapperJsonContext.Default.HealthResponse, ctx.RequestAborted);
    }

    public async Task HandleAgentCardAsync(HttpContext ctx)
    {
        var cached = _lifecycle.CachedAgentCardJson;
        if (!string.IsNullOrEmpty(cached))
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(cached, ctx.RequestAborted);
            return;
        }

        // Fallback: live fetch before registration finishes
        using var resp = await _upstreamHttp.GetAsync($"{_config.UpstreamA2AUrl}/.well-known/agent-card.json", ctx.RequestAborted);
        ctx.Response.StatusCode = (int)resp.StatusCode;
        ctx.Response.ContentType = resp.Content.Headers.ContentType?.ToString() ?? "application/json";
        await resp.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    public async Task HandleProxyAsync(HttpContext ctx)
    {
        var nodeId = _lifecycle.NodeId;
        if (!_lifecycle.IsRegistered || string.IsNullOrEmpty(nodeId))
        {
            await WriteErrorAsync(ctx, StatusCodes.Status503ServiceUnavailable, "Wrapper is still initializing.");
            return;
        }

        var authHeader = ctx.Request.Headers.Authorization.ToString();
        var validation = await _jwksVerifier.ValidateInvokeTokenAsync(authHeader, nodeId, ctx.RequestAborted);
        if (!validation.IsValid)
        {
            await WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, validation.FailureReason ?? "Unauthorized.");
            return;
        }

        var incomingPath = ctx.Request.Path.Value;
        var targetPath = string.IsNullOrEmpty(incomingPath) || incomingPath == "/"
            ? _lifecycle.UpstreamRpcPath
            : incomingPath;
        var query = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : string.Empty;
        var targetUri = $"{_config.UpstreamA2AUrl}{targetPath}{query}";

        _lifecycle.IncrementInFlight();
        try
        {
            using var upstreamReq = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), targetUri);

            if (ctx.Request.ContentLength > 0 ||
                ctx.Request.Headers.ContainsKey("Transfer-Encoding") ||
                HttpMethods.IsPost(ctx.Request.Method) ||
                HttpMethods.IsPut(ctx.Request.Method) ||
                HttpMethods.IsPatch(ctx.Request.Method))
            {
                // Buffer small JSON-RPC request bodies safely so HttpClient sends clean Content-Length
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
                var reqContent = new ByteArrayContent(ms.ToArray());
                if (!string.IsNullOrWhiteSpace(ctx.Request.ContentType) &&
                    MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType))
                {
                    reqContent.Headers.ContentType = mediaType;
                }
                upstreamReq.Content = reqContent;
            }

            foreach (var header in ctx.Request.Headers)
            {
                if (HopByHopHeaders.Contains(header.Key))
                    continue;
                if (header.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                    continue;

                upstreamReq.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }

            if (_upstreamAuthHeader is { } customAuth)
            {
                upstreamReq.Headers.TryAddWithoutValidation(customAuth.Name, customAuth.Value);
            }

            using var upstreamResp = await _upstreamHttp.SendAsync(
                upstreamReq,
                HttpCompletionOption.ResponseHeadersRead,
                ctx.RequestAborted);

            ctx.Response.StatusCode = (int)upstreamResp.StatusCode;

            foreach (var header in upstreamResp.Headers)
            {
                if (HopByHopHeaders.Contains(header.Key)) continue;
                ctx.Response.Headers[header.Key] = header.Value.ToArray();
            }

            foreach (var header in upstreamResp.Content.Headers)
            {
                if (HopByHopHeaders.Contains(header.Key)) continue;
                ctx.Response.Headers[header.Key] = header.Value.ToArray();
            }

            var isSse = string.Equals(
                upstreamResp.Content.Headers.ContentType?.MediaType,
                "text/event-stream",
                StringComparison.OrdinalIgnoreCase);

            await using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(ctx.RequestAborted);
            if (isSse)
            {
                ctx.Response.Headers.CacheControl = "no-cache";
                var buffer = new byte[4096];
                int bytesRead;
                while ((bytesRead = await upstreamStream.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead), ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            }
            else if (IsJson(upstreamResp) && upstreamResp.Content.Headers.ContentLength is null or <= MaxInspectedBytes)
            {
                // Small JSON answers are read whole, to note the tasks they report (busy tracking).
                using var buffer = new MemoryStream();
                await upstreamStream.CopyToAsync(buffer, ctx.RequestAborted);
                ObserveTasks(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
                buffer.Position = 0;
                await buffer.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
            else
            {
                await upstreamStream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
            }
        }
        finally
        {
            _lifecycle.DecrementInFlight();
        }
    }

    private const long MaxInspectedBytes = 4 * 1024 * 1024;

    private static bool IsJson(HttpResponseMessage resp) =>
        resp.Content.Headers.ContentType?.MediaType is { } mt &&
        (mt.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mt.EndsWith("+json", StringComparison.OrdinalIgnoreCase));

    /// <summary>Notes a task in a JSON-RPC answer ({"result":{"id","status":{"state"}}}) for busy tracking.</summary>
    private void ObserveTasks(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                result.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
                status.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String)
            {
                _lifecycle.ObserveTask(id.GetString()!, state.GetString());
            }
        }
        catch (JsonException)
        {
            // not JSON after all: nothing to note
        }
    }

    private static async Task WriteErrorAsync(HttpContext ctx, int statusCode, string message)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json";
        await JsonSerializer.SerializeAsync(
            ctx.Response.Body,
            new ErrorResponse(message),
            WrapperJsonContext.Default.ErrorResponse,
            ctx.RequestAborted);
    }

    private static (string Name, string Value)? ParseHeader(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var idx = raw.IndexOf(':');
        if (idx <= 0) return null;
        var name = raw[..idx].Trim();
        var value = raw[(idx + 1)..].Trim();
        return string.IsNullOrEmpty(name) ? null : (name, value);
    }
}
