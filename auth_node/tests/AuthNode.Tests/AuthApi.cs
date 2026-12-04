using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AuthNode.Tests;

/// <summary>
/// Runs the real app in memory with its own SQLite file, and plays the router
/// the way newrouter/services/AuthService.cs does: the router key as
/// "Authorization: Bearer", the caller's token in the body (check/filter) or
/// in X-Caller-Token (admin routes), camelCase JSON.
/// </summary>
public sealed class AuthApi : IDisposable
{
    public const string RouterKey = "test-router-key-0123456789abcdef0123456789";

    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "authnode-tests-" + Guid.NewGuid().ToString("N"));
    public HttpClient Http { get; }
    public string DbPath { get; }

    /// <summary>
    /// Secret of the "admin" node, created through the real `bootstrap-admin`
    /// code path. Null if the database already had an admin (e.g. a restart
    /// on an existing dbDir) or <paramref name="bootstrapAdmin"/> was false.
    /// </summary>
    public string? AdminSecret { get; }

    public AuthApi(int tokenLifetimeSeconds = 900, string? dbDir = null, bool bootstrapAdmin = true)
    {
        DbPath = Path.Combine(dbDir ?? _dir, "auth.db");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AUTH_ROUTER_KEY", RouterKey);
            b.UseSetting("AUTH_DB_PATH", DbPath);
            b.UseSetting("AUTH_TOKEN_LIFETIME_SECONDS", tokenLifetimeSeconds.ToString());
        });
        Http = _factory.CreateClient();   // starts the app, which creates the schema
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RouterKey);
        if (bootstrapAdmin) AdminSecret = RunBootstrap(DbPath).Stdout;
    }

    /// <summary>Runs `AuthNode bootstrap-admin [args]` against a database.</summary>
    public static (int Exit, string? Stdout, string Stderr) RunBootstrap(string dbPath, params string[] args)
    {
        using StringWriter stdout = new(), stderr = new();
        var exit = Bootstrap.Run(args, dbPath, stdout, stderr);
        var secret = stdout.ToString().Trim();
        return (exit, secret.Length == 0 ? null : secret, stderr.ToString());
    }

    /// <param name="caller">Sent as X-Caller-Token (admin routes).</param>
    public async Task<HttpResponseMessage> Send(HttpMethod method, string url, object? json = null, string? caller = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (json is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
        if (caller is not null) req.Headers.Add("X-Caller-Token", caller);
        return await Http.SendAsync(req);
    }

    public static async Task<JsonNode> Json(HttpResponseMessage r) =>
        JsonNode.Parse(await r.Content.ReadAsStringAsync()) ?? throw new InvalidOperationException("empty body");

    /// <returns>(nodeId, oneTimeSecret)</returns>
    public async Task<(string Id, string Secret)> Register(string? nodeId = null)
    {
        var r = await Send(HttpMethod.Post, "/auth/nodes", new { nodeId, host = "10.0.0.9:9000" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await Json(r);
        return (j["nodeId"]!.GetValue<string>(), j["oneTimeSecret"]!.GetValue<string>());
    }

    public async Task<string> Login(string id, string secret)
    {
        var r = await Send(HttpMethod.Post, "/auth/node/login", new { nodeId = id, secret });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await Json(r))["token"]!.GetValue<string>();
    }

    public Task<string> AdminToken() =>
        Login("admin", AdminSecret ?? throw new InvalidOperationException("This instance didn't bootstrap an admin"));

    public Task<HttpResponseMessage> Check(string? callerToken, string target, string action) =>
        Send(HttpMethod.Post, "/auth/permissions/check", new { callerToken, targetNodeId = target, action });

    public async Task<bool> Allowed(string token, string target, string action = "invoke")
    {
        var r = await Check(token, target, action);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return (await Json(r))["allowed"]!.GetValue<bool>();
    }

    public Task<HttpResponseMessage> Grant(string adminToken, string node, params string[] targets) =>
        Send(HttpMethod.Patch, $"/auth/nodes/{node}", new { addAllowedNodes = targets }, adminToken);

    public void Dispose()
    {
        Http.Dispose();
        _factory.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
