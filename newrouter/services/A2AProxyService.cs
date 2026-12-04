using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using A2A;

namespace newrouter.services;

public sealed class A2AProxyService : IA2AProxyService
{
    private readonly HttpClient _http;
    private readonly IRouterTokenService _tokenService;

    public A2AProxyService(HttpClient http, IRouterTokenService tokenService)
    {
        _http = http;
        _tokenService = tokenService;
    }

    public async Task<AgentCard> GetExtendedAgentCardAsync(string nodeId, string hostUrl, CancellationToken ct = default)
    {
        var result = await SendJsonRpcAsync(nodeId, hostUrl, "agent/authenticatedExtendedCard", new { }, ct);
        return result.Deserialize<AgentCard>()!;
    }

    public Task<JsonElement> SendMessageAsync(string nodeId, string hostUrl, JsonElement payload, CancellationToken ct = default) =>
        SendJsonRpcAsync(nodeId, hostUrl, "message/send", payload, ct);

    public IAsyncEnumerable<string> SendStreamingMessageAsync(
        string nodeId,
        string hostUrl,
        JsonElement payload,
        CancellationToken ct = default) =>
        StreamJsonRpcAsync(nodeId, hostUrl, "message/stream", payload, ct);

    public Task<JsonElement> GetTaskAsync(string nodeId, string hostUrl, string taskId, int? historyLength, CancellationToken ct = default)
    {
        object @params = historyLength.HasValue
            ? new { id = taskId, historyLength = historyLength.Value }
            : new { id = taskId };
        return SendJsonRpcAsync(nodeId, hostUrl, "tasks/get", @params, ct);
    }

    public IAsyncEnumerable<string> SubscribeToTaskAsync(
        string nodeId,
        string hostUrl,
        string taskId,
        CancellationToken ct = default) =>
        StreamJsonRpcAsync(nodeId, hostUrl, "tasks/resubscribe", new { id = taskId }, ct);

    public Task<JsonElement> CancelTaskAsync(string nodeId, string hostUrl, string taskId, CancellationToken ct = default) =>
        SendJsonRpcAsync(nodeId, hostUrl, "tasks/cancel", new { id = taskId }, ct);

    private async Task<JsonElement> SendJsonRpcAsync(string nodeId, string hostUrl, string method, object @params, CancellationToken ct)
    {
        using var req = CreateJsonRpcRequest(nodeId, hostUrl, method, @params, out var requestId);
        var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();

        JsonElement doc;
        try
        {
            doc = await resp.Content.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (JsonException)
        {
            throw NotJsonRpc(nodeId);
        }

        // Only a JSON-RPC answer to this very request is passed on: a hostUrl pointing at some
        // other (internal) service can't be used to read that service's responses.
        if (doc.ValueKind != JsonValueKind.Object ||
            !doc.TryGetProperty("jsonrpc", out var version) || version.ValueKind != JsonValueKind.String || version.GetString() != "2.0" ||
            !doc.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != requestId ||
            !(doc.TryGetProperty("result", out _) || doc.TryGetProperty("error", out _)))
        {
            throw NotJsonRpc(nodeId);
        }

        return doc.TryGetProperty("result", out var result) ? result : doc;
    }

    private static InvalidOperationException NotJsonRpc(string nodeId) =>
        new($"Node '{nodeId}' did not answer with a JSON-RPC response to the request.");

    private async IAsyncEnumerable<string> StreamJsonRpcAsync(
        string nodeId,
        string hostUrl,
        string method,
        object @params,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var req = CreateJsonRpcRequest(nodeId, hostUrl, method, @params, out _);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        while (!reader.EndOfStream && !ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (!string.IsNullOrWhiteSpace(line))
            {
                yield return line;
            }
        }
    }

    private HttpRequestMessage CreateJsonRpcRequest(string nodeId, string hostUrl, string method, object @params, out string requestId)
    {
        requestId = Guid.NewGuid().ToString("N");
        var (token, _) = _tokenService.IssueNodeInvokeToken(nodeId);
        var req = new HttpRequestMessage(HttpMethod.Post, hostUrl.TrimEnd('/'));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = JsonContent.Create(new
        {
            jsonrpc = "2.0",
            id = requestId,
            method,
            @params
        });
        return req;
    }
}
