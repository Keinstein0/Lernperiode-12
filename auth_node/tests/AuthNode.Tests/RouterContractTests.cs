using System.Net;
using System.Net.Http.Json;

namespace AuthNode.Tests;

// Copies of the router's types (newrouter/models/NodePermissionModel.cs). If the
// router changes these, update them here and these tests show what breaks.
internal sealed record NodePermissionModel
{
    public required string NodeId { get; init; }
    public bool IsAdmin { get; init; }
    public IReadOnlyList<string> AllowedTargetNodes { get; init; } = [];
}
internal sealed record AuthLoginRequest(string NodeId, string Secret);
internal sealed record AuthLoginResponse(string Token, DateTimeOffset ExpiresAt);
internal sealed record PermissionCheckRequest(string CallerToken, string TargetNodeId, string Action);
internal sealed record PermissionCheckResponse(bool Allowed, string? Reason = null);
internal sealed record PermissionFilterRequest(string CallerToken, IReadOnlyList<string> NodeIds, string Action);
internal sealed record PermissionFilterResponse(IReadOnlyList<string> AllowedNodeIds);
internal sealed record RegisterAuthNodeRequest(string? NodeId);
internal sealed record RegisterAuthNodeResponse(string NodeId, string OneTimeSecret);
internal sealed record UpdatePermissionsRequest(IReadOnlyList<string>? AddAllowedNodes, IReadOnlyList<string>? RemoveAllowedNodes);

/// <summary>
/// Talks to the Auth node exactly like newrouter/services/AuthService.cs:
/// PostAsJsonAsync / ReadFromJsonAsync with the default web JSON settings,
/// the router key as bearer, the caller in the body or in X-Caller-Token.
/// </summary>
public sealed class RouterContractTests : IDisposable
{
    private readonly AuthApi _api = new();
    public void Dispose() => _api.Dispose();
    private HttpClient Http => _api.Http;   // already sends Authorization: Bearer <router key>

    private async Task<T> Ok<T>(HttpResponseMessage r)
    {
        r.EnsureSuccessStatusCode();                       // what AuthService does
        return (await r.Content.ReadFromJsonAsync<T>())!;
    }

    private HttpRequestMessage CallerRequest(HttpMethod m, string url, string caller)
    {
        var req = new HttpRequestMessage(m, url);
        req.Headers.Add("X-Caller-Token", caller);
        return req;
    }

    [Fact]
    public async Task Every_call_the_router_makes_round_trips_through_its_own_types()
    {
        // RegisterNodeAsync
        var b2 = await Ok<RegisterAuthNodeResponse>(await Http.PostAsJsonAsync("auth/nodes", new RegisterAuthNodeRequest("b2")));
        var a4 = await Ok<RegisterAuthNodeResponse>(await Http.PostAsJsonAsync("auth/nodes", new RegisterAuthNodeRequest("a4")));
        var anon = await Ok<RegisterAuthNodeResponse>(await Http.PostAsJsonAsync("auth/nodes", new RegisterAuthNodeRequest(null)));
        Assert.Equal("b2", b2.NodeId);
        Assert.StartsWith("sk_", b2.OneTimeSecret);
        Assert.StartsWith("node-", anon.NodeId);

        // LoginNodeAsync
        var login = await Ok<AuthLoginResponse>(await Http.PostAsJsonAsync("auth/node/login", new AuthLoginRequest("a4", a4.OneTimeSecret)));
        Assert.StartsWith("at_", login.Token);
        Assert.True(login.ExpiresAt > DateTimeOffset.UtcNow);
        var admin = (await Ok<AuthLoginResponse>(await Http.PostAsJsonAsync("auth/node/login",
            new AuthLoginRequest("admin", _api.AdminSecret!)))).Token;

        // CheckPermissionAsync: denied, then granted via UpdateNodePermissionsAsync
        var check = new PermissionCheckRequest(login.Token, "b2", "invoke");
        Assert.False((await Ok<PermissionCheckResponse>(await Http.PostAsJsonAsync("auth/permissions/check", check))).Allowed);

        using (var patch = CallerRequest(HttpMethod.Patch, "auth/nodes/a4", admin))
        {
            patch.Content = JsonContent.Create(new UpdatePermissionsRequest(["b2"], null));
            var updated = await Ok<NodePermissionModel>(await Http.SendAsync(patch));
            Assert.Equal(["b2"], updated.AllowedTargetNodes);
        }
        var allowed = await Ok<PermissionCheckResponse>(await Http.PostAsJsonAsync("auth/permissions/check", check));
        Assert.True(allowed.Allowed);
        Assert.Equal("granted", allowed.Reason);

        // FilterNodesAsync
        var filtered = await Ok<PermissionFilterResponse>(await Http.PostAsJsonAsync("auth/permissions/filter",
            new PermissionFilterRequest(login.Token, ["b2", anon.NodeId, "ghost"], "read")));
        Assert.Equal(["b2"], filtered.AllowedNodeIds);

        // ListNodesAsync / GetNodeAsync
        using (var list = CallerRequest(HttpMethod.Get, "auth/nodes", admin))
        {
            var nodes = await Ok<IReadOnlyList<NodePermissionModel>>(await Http.SendAsync(list));
            Assert.Contains(nodes, n => n is { NodeId: "admin", IsAdmin: true });
            Assert.Contains(nodes, n => n.NodeId == "a4" && n.AllowedTargetNodes.SequenceEqual(["b2"]));
        }
        using (var get = CallerRequest(HttpMethod.Get, "auth/nodes/b2", admin))
            Assert.Equal("b2", (await Ok<NodePermissionModel>(await Http.SendAsync(get))).NodeId);
        using (var missing = CallerRequest(HttpMethod.Get, "auth/nodes/ghost", admin))
            Assert.Equal(HttpStatusCode.NotFound, (await Http.SendAsync(missing)).StatusCode);   // router maps 404 -> null

        // PromoteNodeAsync
        using (var promote = CallerRequest(HttpMethod.Post, "auth/nodes/b2/promote", admin))
            Assert.True((await Ok<NodePermissionModel>(await Http.SendAsync(promote))).IsAdmin);

        // DeleteNodeAsync: success, then 404 (router maps it to false)
        using (var del = CallerRequest(HttpMethod.Delete, "auth/nodes/a4", admin))
            (await Http.SendAsync(del)).EnsureSuccessStatusCode();
        using (var again = CallerRequest(HttpMethod.Delete, "auth/nodes/a4", admin))
            Assert.Equal(HttpStatusCode.NotFound, (await Http.SendAsync(again)).StatusCode);
    }

    // uniskv2-interactions.md, router table: tool -> /auth/permissions/check action
    [Theory]
    [InlineData("get_node", "read")]
    [InlineData("get_extended_agent_card", "read")]
    [InlineData("send_task", "invoke")]
    [InlineData("send_task_stream", "invoke")]
    [InlineData("get_task", "read")]
    [InlineData("subscribe_task", "read")]
    [InlineData("cancel_task", "invoke")]
    public async Task Router_tool_check_is_denied_until_granted(string tool, string action)
    {
        var (a4, s) = await _api.Register("a4");
        await _api.Register("b2");
        var token = await _api.Login(a4, s);

        Assert.False(await _api.Allowed(token, "b2", action), $"{tool}: a fresh node must have 0 permissions");
        await _api.Grant(await _api.AdminToken(), "a4", "b2");
        Assert.True(await _api.Allowed(token, "b2", action), $"{tool}: granted node must pass");
    }

    // Lists the router forwards from MCP input must never crash the Auth node.
    [Theory]
    [InlineData("POST", "/auth/permissions/filter", """{"callerToken":"x","nodeIds":["a4",null],"action":"read"}""")]
    [InlineData("PATCH", "/auth/nodes/a4", """{"addAllowedNodes":[null]}""")]
    [InlineData("PATCH", "/auth/nodes/a4", """{"removeAllowedNodes":[null]}""")]
    public async Task Null_ids_are_a_400_not_a_500(string method, string url, string body)
    {
        await _api.Register("a4");
        var req = new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        req.Headers.Add("X-Caller-Token", await _api.AdminToken());
        var r = await _api.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("invalid_request", (await AuthApi.Json(r))["error"]!.GetValue<string>());
    }
}
