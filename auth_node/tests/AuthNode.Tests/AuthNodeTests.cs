using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace AuthNode.Tests;

public sealed class RouterKeyTests : IDisposable
{
    private readonly AuthApi _api = new();
    public void Dispose() => _api.Dispose();

    [Theory]
    [InlineData("POST", "/auth/node/login")]
    [InlineData("POST", "/auth/permissions/check")]
    [InlineData("POST", "/auth/permissions/filter")]
    [InlineData("POST", "/auth/nodes")]
    [InlineData("GET", "/auth/nodes")]
    [InlineData("GET", "/auth/nodes/admin")]
    [InlineData("PATCH", "/auth/nodes/admin")]
    [InlineData("POST", "/auth/nodes/admin/promote")]
    [InlineData("DELETE", "/auth/nodes/admin")]
    public async Task Every_auth_route_needs_the_router_key_as_bearer(string method, string url)
    {
        foreach (var auth in new AuthenticationHeaderValue?[] { null, new("Bearer", "wrong-key"), new("Basic", "eDp5") })
        {
            var req = new HttpRequestMessage(new HttpMethod(method), url) { Headers = { Authorization = auth } };
            var r = await SendWithout(req);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Equal("invalid_router_key", (await AuthApi.Json(r))["error"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task The_old_X_Router_Key_header_is_not_accepted()
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/auth/nodes");
        req.Headers.Add("X-Router-Key", AuthApi.RouterKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendWithout(req)).StatusCode);
    }

    private async Task<HttpResponseMessage> SendWithout(HttpRequestMessage req)
    {
        var saved = _api.Http.DefaultRequestHeaders.Authorization;
        _api.Http.DefaultRequestHeaders.Authorization = null;
        try { return await _api.Http.SendAsync(req); }
        finally { _api.Http.DefaultRequestHeaders.Authorization = saved; }
    }

    [Fact]
    public async Task Health_needs_no_key()
    {
        _api.Http.DefaultRequestHeaders.Authorization = null;
        Assert.Equal(HttpStatusCode.OK, (await _api.Http.GetAsync("/healthz")).StatusCode);
    }
}

public sealed class RegistrationAndLoginTests : IDisposable
{
    private readonly AuthApi _api = new();
    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Registration_returns_a_one_time_secret_and_no_permissions()
    {
        var r = await _api.Send(HttpMethod.Post, "/auth/nodes", new { nodeId = "b2-coder", name = "Coder", host = "10.0.0.5:9000" });
        Assert.Equal(HttpStatusCode.Created, r.StatusCode);
        var j = await AuthApi.Json(r);
        Assert.Equal("b2-coder", j["nodeId"]!.GetValue<string>());
        Assert.StartsWith("sk_", j["oneTimeSecret"]!.GetValue<string>());

        // the secret is never shown again, and the node starts with no permissions
        var admin = await _api.AdminToken();
        var view = await AuthApi.Json(await _api.Send(HttpMethod.Get, "/auth/nodes/b2-coder", caller: admin));
        Assert.DoesNotContain("secret", view.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("10.0.0.5:9000", view["host"]!.GetValue<string>());
        Assert.False(view["isAdmin"]!.GetValue<bool>());
        Assert.Empty(view["allowedTargetNodes"]!.AsArray());
    }

    [Fact]
    public async Task Registration_without_id_generates_one()
    {
        // the router sends {"nodeId": null} when the node didn't ask for an id
        var (id, _) = await _api.Register(null);
        Assert.StartsWith("node-", id);
    }

    [Fact]
    public async Task Duplicate_and_invalid_ids_are_rejected()
    {
        await _api.Register("dup");
        Assert.Equal(HttpStatusCode.Conflict, (await _api.Send(HttpMethod.Post, "/auth/nodes", new { nodeId = "dup" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Send(HttpMethod.Post, "/auth/nodes", new { nodeId = "../evil" })).StatusCode);
    }

    [Fact]
    public async Task Json_login_returns_a_token_with_its_expiry()
    {
        var (id, secret) = await _api.Register("n1");
        var r = await _api.Send(HttpMethod.Post, "/auth/node/login", new { nodeId = id, secret });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var j = await AuthApi.Json(r);
        Assert.StartsWith("at_", j["token"]!.GetValue<string>());
        Assert.Equal("Bearer", j["tokenType"]!.GetValue<string>());
        Assert.Equal(900, j["expiresIn"]!.GetValue<int>());
        var expiresAt = j["expiresAt"]!.GetValue<DateTimeOffset>();
        Assert.InRange(expiresAt, DateTimeOffset.UtcNow.AddSeconds(890), DateTimeOffset.UtcNow.AddSeconds(910));
        Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task Form_login_is_oauth_client_credentials()
    {
        var (id, secret) = await _api.Register("n1");
        var form = await _api.Http.PostAsync("/auth/node/login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["grant_type"] = "client_credentials", ["client_id"] = id, ["client_secret"] = secret }));
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        var j = await AuthApi.Json(form);
        Assert.StartsWith("at_", j["access_token"]!.GetValue<string>());
        Assert.Equal("Bearer", j["token_type"]!.GetValue<string>());
        Assert.Equal(900, j["expires_in"]!.GetValue<int>());
    }

    [Fact]
    public async Task Bad_credentials_are_rejected()
    {
        var (id, _) = await _api.Register("n2");
        async Task<(HttpStatusCode, string)> Json(object body)
        {
            var r = await _api.Send(HttpMethod.Post, "/auth/node/login", body);
            return (r.StatusCode, (await AuthApi.Json(r))["error"]!.GetValue<string>());
        }
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_client"), await Json(new { nodeId = id, secret = "sk_wrong" }));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_client"), await Json(new { nodeId = "ghost", secret = "x" }));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), await Json(new { nodeId = id }));

        async Task<(HttpStatusCode, string)> Form(Dictionary<string, string> f)
        {
            var r = await _api.Http.PostAsync("/auth/node/login", new FormUrlEncodedContent(f));
            return (r.StatusCode, (await AuthApi.Json(r))["error"]!.GetValue<string>());
        }
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"),
            await Form(new() { ["client_id"] = id, ["client_secret"] = "x" }));          // RFC 6749 §4.4.2
        Assert.Equal((HttpStatusCode.BadRequest, "unsupported_grant_type"),
            await Form(new() { ["grant_type"] = "password", ["client_id"] = id, ["client_secret"] = "x" }));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_client"),
            await Form(new() { ["grant_type"] = "client_credentials", ["client_id"] = id, ["client_secret"] = "x" }));
    }

    [Fact]
    public async Task Malformed_json_is_a_clean_400()
    {
        var r = await _api.Http.PostAsync("/auth/nodes", new StringContent("{not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("invalid_request", (await AuthApi.Json(r))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Json_keys_are_matched_case_insensitively()
    {
        var r = await _api.Send(HttpMethod.Post, "/auth/nodes", new { NodeId = "Pascal" });
        Assert.Equal("Pascal", (await AuthApi.Json(r))["nodeId"]!.GetValue<string>());
    }
}

public sealed class PermissionTests : IDisposable
{
    private readonly AuthApi _api = new();
    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task New_nodes_can_do_nothing_until_an_admin_grants_access()
    {
        var (a4, a4Secret) = await _api.Register("a4");
        var (b2, b2Secret) = await _api.Register("b2");
        var a4Token = await _api.Login(a4, a4Secret);

        Assert.False(await _api.Allowed(a4Token, "b2", "read"));
        Assert.False(await _api.Allowed(a4Token, "b2", "invoke"));

        var admin = await _api.AdminToken();
        var granted = await AuthApi.Json(await _api.Grant(admin, "a4", "b2"));
        Assert.Equal("b2", granted["allowedTargetNodes"]![0]!.GetValue<string>());

        Assert.True(await _api.Allowed(a4Token, "b2", "read"));
        Assert.True(await _api.Allowed(a4Token, "b2", "invoke"));

        // grants are one-way: b2 still can't reach a4
        var b2Token = await _api.Login(b2, b2Secret);
        Assert.False(await _api.Allowed(b2Token, "a4", "invoke"));

        // revoke
        await _api.Send(HttpMethod.Patch, "/auth/nodes/a4", new { removeAllowedNodes = new[] { "b2" } }, admin);
        Assert.False(await _api.Allowed(a4Token, "b2"));
    }

    [Fact]
    public async Task Check_answer_has_reason_and_caller()
    {
        var (id, s) = await _api.Register("n1");
        var j = await AuthApi.Json(await _api.Check(await _api.Login(id, s), "admin", "read"));
        Assert.False(j["allowed"]!.GetValue<bool>());
        Assert.Equal("no permission for this target", j["reason"]!.GetValue<string>());
        Assert.Equal("n1", j["callerNodeId"]!.GetValue<string>());
    }

    [Fact]
    public async Task Self_read_admin_and_unknown_targets()
    {
        var (id, secret) = await _api.Register("solo");
        var token = await _api.Login(id, secret);
        Assert.True(await _api.Allowed(token, "solo", "read"));
        Assert.False(await _api.Allowed(token, "solo", "invoke"));

        var admin = await _api.AdminToken();
        Assert.True(await _api.Allowed(admin, "solo", "invoke"));
        Assert.False(await _api.Allowed(admin, "does-not-exist", "read"));
    }

    [Fact]
    public async Task Filter_keeps_order_and_drops_what_is_not_allowed()
    {
        var (a4, s) = await _api.Register("a4");
        foreach (var n in new[] { "x", "y", "z" }) await _api.Register(n);
        await _api.Grant(await _api.AdminToken(), "a4", "z", "x");
        var token = await _api.Login(a4, s);

        var r = await _api.Send(HttpMethod.Post, "/auth/permissions/filter",
            new { callerToken = token, nodeIds = new[] { "z", "y", "ghost", "x", "a4", "x" }, action = "invoke" });
        var j = await AuthApi.Json(r);
        Assert.Equal(["z", "x"], j["allowedNodeIds"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("a4", j["callerNodeId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("at_forged")]
    [InlineData("")]
    [InlineData(null)]
    public async Task An_invalid_caller_token_is_a_no_not_an_error(string? token)
    {
        // The router's own request is valid; it's the caller that isn't (like OAuth token introspection).
        var check = await _api.Check(token, "admin", "read");
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        var j = await AuthApi.Json(check);
        Assert.False(j["allowed"]!.GetValue<bool>());
        Assert.Equal("invalid caller token", j["reason"]!.GetValue<string>());
        Assert.Null(j["callerNodeId"]);

        var filter = await _api.Send(HttpMethod.Post, "/auth/permissions/filter",
            new { callerToken = token, nodeIds = new[] { "admin" }, action = "read" });
        Assert.Equal(HttpStatusCode.OK, filter.StatusCode);
        Assert.Empty((await AuthApi.Json(filter))["allowedNodeIds"]!.AsArray());
    }

    [Fact]
    public async Task Bad_actions_and_missing_fields_are_400()
    {
        var admin = await _api.AdminToken();
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Check(admin, "admin", "delete")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Send(HttpMethod.Post, "/auth/permissions/check",
            new { callerToken = admin, action = "read" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Send(HttpMethod.Post, "/auth/permissions/filter",
            new { callerToken = admin, action = "read" })).StatusCode);
    }
}

public sealed class TokenExpiryTests : IDisposable
{
    private readonly AuthApi _api = new(tokenLifetimeSeconds: 1);
    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Tokens_stop_working_when_they_expire()
    {
        var admin = await _api.AdminToken();
        Assert.True(await _api.Allowed(admin, "admin", "read"));
        Assert.Equal(HttpStatusCode.OK, (await _api.Send(HttpMethod.Get, "/auth/nodes", caller: admin)).StatusCode);
        await Task.Delay(2100);
        Assert.False(await _api.Allowed(admin, "admin", "read"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Send(HttpMethod.Get, "/auth/nodes", caller: admin)).StatusCode);
    }
}

public sealed class AdminTests : IDisposable
{
    private readonly AuthApi _api = new();
    public void Dispose() => _api.Dispose();

    [Fact]
    public async Task Admin_routes_need_an_admin_in_X_Caller_Token()
    {
        var (id, s) = await _api.Register("plain");
        var plain = await _api.Login(id, s);
        var none = await _api.Send(HttpMethod.Get, "/auth/nodes");
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("invalid_token", (await AuthApi.Json(none))["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Send(HttpMethod.Get, "/auth/nodes", caller: plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Grant(plain, "plain", "admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Send(HttpMethod.Post, "/auth/nodes/plain/promote", caller: plain)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await _api.Send(HttpMethod.Delete, "/auth/nodes/plain", caller: plain)).StatusCode);
    }

    [Fact]
    public async Task List_get_and_patch_validation()
    {
        var admin = await _api.AdminToken();
        await _api.Register("n1");
        var list = (await AuthApi.Json(await _api.Send(HttpMethod.Get, "/auth/nodes", caller: admin))).AsArray();
        Assert.Equal(["admin", "n1"], list.Select(n => n!["nodeId"]!.GetValue<string>()));
        Assert.True(list[0]!["isAdmin"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.NotFound, (await _api.Send(HttpMethod.Get, "/auth/nodes/ghost", caller: admin)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _api.Grant(admin, "ghost", "n1")).StatusCode);
        var unknown = await _api.Grant(admin, "n1", "ghost");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("ghost", (await AuthApi.Json(unknown))["errorDescription"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await _api.Grant(admin, "n1", "n1")).StatusCode);
    }

    [Fact]
    public async Task Patch_accepts_the_routers_nulls()
    {
        // The router serializes unset lists as null: {"addAllowedNodes":["n2"],"removeAllowedNodes":null}
        var admin = await _api.AdminToken();
        await _api.Register("n1");
        await _api.Register("n2");
        var r = await _api.Send(HttpMethod.Patch, "/auth/nodes/n1",
            new { addAllowedNodes = new[] { "n2" }, removeAllowedNodes = (string[]?)null }, admin);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("n2", (await AuthApi.Json(r))["allowedTargetNodes"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Promote_makes_a_node_admin()
    {
        var admin = await _api.AdminToken();
        var (id, s) = await _api.Register("n1");
        await _api.Register("n2");
        var r = await AuthApi.Json(await _api.Send(HttpMethod.Post, "/auth/nodes/n1/promote", caller: admin));
        Assert.True(r["isAdmin"]!.GetValue<bool>());
        Assert.True(await _api.Allowed(await _api.Login(id, s), "n2", "invoke"));
        Assert.Equal(HttpStatusCode.NotFound, (await _api.Send(HttpMethod.Post, "/auth/nodes/ghost/promote", caller: admin)).StatusCode);
    }

    [Fact]
    public async Task Delete_kills_access_immediately_and_removes_grants_both_ways()
    {
        var admin = await _api.AdminToken();
        var (a4, s) = await _api.Register("a4");
        await _api.Register("b2");
        await _api.Grant(admin, "a4", "b2");
        await _api.Grant(admin, "b2", "a4");
        var a4Token = await _api.Login(a4, s);

        Assert.Equal(HttpStatusCode.NoContent, (await _api.Send(HttpMethod.Delete, "/auth/nodes/a4", caller: admin)).StatusCode);

        Assert.False(await _api.Allowed(a4Token, "b2", "read"));                       // token dead right away
        var login = await _api.Send(HttpMethod.Post, "/auth/node/login", new { nodeId = "a4", secret = s });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);                    // can't log in again
        var b2 = await AuthApi.Json(await _api.Send(HttpMethod.Get, "/auth/nodes/b2", caller: admin));
        Assert.Empty(b2["allowedTargetNodes"]!.AsArray());                              // grant to it is gone
        Assert.Equal(HttpStatusCode.NotFound, (await _api.Send(HttpMethod.Delete, "/auth/nodes/a4", caller: admin)).StatusCode);
        await _api.Register("a4");                                                      // id is free again
    }

    [Fact]
    public async Task The_last_admin_cannot_be_deleted()
    {
        var admin = await _api.AdminToken();
        Assert.Equal(HttpStatusCode.Conflict, (await _api.Send(HttpMethod.Delete, "/auth/nodes/admin", caller: admin)).StatusCode);

        await _api.Register("second");
        await _api.Send(HttpMethod.Post, "/auth/nodes/second/promote", caller: admin);
        Assert.Equal(HttpStatusCode.NoContent, (await _api.Send(HttpMethod.Delete, "/auth/nodes/admin", caller: admin)).StatusCode);
    }
}

/// <summary>Each test runs the app twice on the same SQLite file, like a container restart.</summary>
public sealed class PersistenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "authnode-persist-" + Guid.NewGuid().ToString("N"));

    // Runs after every AuthApi in the test is disposed, so Windows no longer holds auth.db open.
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Identities_and_grants_survive_a_restart()
    {
        string secret;
        using (var first = new AuthApi(dbDir: _dir))
        {
            (_, secret) = await first.Register("keeper");
            await first.Register("target");
            await first.Grant(await first.AdminToken(), "keeper", "target");
        }
        using var second = new AuthApi(dbDir: _dir);
        var token = await second.Login("keeper", secret);
        Assert.True(await second.Allowed(token, "target"));
    }

    [Fact]
    public async Task Deleted_bootstrap_admin_stays_deleted_after_a_restart()
    {
        string bootSecret, realAdminSecret;
        using (var first = new AuthApi(dbDir: _dir))
        {
            bootSecret = first.AdminSecret!;
            var boot = await first.AdminToken();
            (_, realAdminSecret) = await first.Register("real-admin");
            await first.Send(HttpMethod.Post, "/auth/nodes/real-admin/promote", caller: boot);
            Assert.Equal(HttpStatusCode.NoContent, (await first.Send(HttpMethod.Delete, "/auth/nodes/admin", caller: boot)).StatusCode);
        }

        using var second = new AuthApi(dbDir: _dir);
        Assert.Null(second.AdminSecret);
        var login = await second.Send(HttpMethod.Post, "/auth/node/login", new { nodeId = "admin", secret = bootSecret });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        var real = await second.Login("real-admin", realAdminSecret);
        Assert.Equal(HttpStatusCode.OK, (await second.Send(HttpMethod.Get, "/auth/nodes", caller: real)).StatusCode);
    }
}

/// <summary>`AuthNode bootstrap-admin`: the only way to create an admin without being one.</summary>
public sealed class BootstrapTests : IDisposable
{
    private readonly AuthApi _api = new(bootstrapAdmin: false);
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "authnode-boot-" + Guid.NewGuid().ToString("N"));
    public void Dispose()
    {
        _api.Dispose();
        try { Directory.Delete(_tmp, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Without_bootstrap_there_is_no_admin_at_all()
    {
        var r = await _api.Send(HttpMethod.Post, "/auth/node/login", new { nodeId = "admin", secret = "sk_anything" });
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_prints_a_one_time_secret_that_logs_in_as_admin()
    {
        var (exit, secret, stderr) = AuthApi.RunBootstrap(_api.DbPath);
        Assert.Equal(0, exit);
        Assert.StartsWith("sk_", secret);
        Assert.DoesNotContain(secret!, stderr);   // stdout carries only the secret
        Assert.Contains("shown only once", stderr);

        var token = await _api.Login("admin", secret!);
        var me = await AuthApi.Json(await _api.Send(HttpMethod.Get, "/auth/nodes/admin", caller: token));
        Assert.True(me["isAdmin"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Secret_file_gets_the_secret_instead_of_stdout()
    {
        var file = Path.Combine(_tmp, "sub", "admin-secret");
        var (exit, stdout, stderr) = AuthApi.RunBootstrap(_api.DbPath, "--secret-file", file);
        Assert.Equal(0, exit);
        Assert.Null(stdout);                                   // nothing in the logs
        var secret = File.ReadAllText(file).Trim();
        Assert.StartsWith("sk_", secret);
        Assert.DoesNotContain(secret, stderr);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        await _api.Login("admin", secret);
    }

    [Fact]
    public void If_missing_is_a_no_op_once_an_admin_exists()
    {
        var file = Path.Combine(_tmp, "admin-secret");
        Assert.Equal(0, AuthApi.RunBootstrap(_api.DbPath, "--if-missing", "--secret-file", file).Exit);
        var first = File.ReadAllText(file);

        var (exit, stdout, stderr) = AuthApi.RunBootstrap(_api.DbPath, "--if-missing", "--secret-file", file);
        Assert.Equal(0, exit);                                 // fine to run on every start
        Assert.Null(stdout);
        Assert.Contains("already exists", stderr);
        Assert.Equal(first, File.ReadAllText(file));           // file untouched
    }

    [Fact]
    public void Bootstrap_is_refused_once_any_admin_exists()
    {
        Assert.Equal(0, AuthApi.RunBootstrap(_api.DbPath, "first").Exit);
        var (exit, secret, stderr) = AuthApi.RunBootstrap(_api.DbPath, "second");
        Assert.Equal(1, exit);
        Assert.Null(secret);
        Assert.Contains("admin already exists", stderr);
    }

    [Fact]
    public async Task Bootstrap_is_refused_even_after_the_bootstrap_admin_was_deleted()
    {
        var token = await _api.Login("admin", AuthApi.RunBootstrap(_api.DbPath).Stdout!);
        await _api.Register("real-admin");
        await _api.Send(HttpMethod.Post, "/auth/nodes/real-admin/promote", caller: token);
        await _api.Send(HttpMethod.Delete, "/auth/nodes/admin", caller: token);

        Assert.Equal(1, AuthApi.RunBootstrap(_api.DbPath).Exit);
    }

    [Fact]
    public async Task Bootstrap_does_not_take_over_an_existing_non_admin_id()
    {
        await _api.Register("taken");
        var (exit, _, stderr) = AuthApi.RunBootstrap(_api.DbPath, "taken");
        Assert.Equal(1, exit);
        Assert.Contains("already taken", stderr);
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("a", "b")]
    [InlineData("--secret-file")]
    [InlineData("--nope")]
    public void Bad_usage_exits_2(params string[] args) =>
        Assert.Equal(2, AuthApi.RunBootstrap(_api.DbPath, args).Exit);

    [Fact]
    public void Concurrent_bootstraps_create_exactly_one_admin()
    {
        var exits = Enumerable.Range(0, 8).AsParallel()
            .Select(i => AuthApi.RunBootstrap(_api.DbPath, $"admin-{i}").Exit).ToList();
        Assert.Equal(1, exits.Count(e => e == 0));
        Assert.Equal(7, exits.Count(e => e == 1));
    }

    [Fact]
    public void The_old_env_var_stops_the_server_from_starting()
    {
        var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AUTH_ROUTER_KEY", AuthApi.RouterKey);
            b.UseSetting("AUTH_DB_PATH", _api.DbPath);
            b.UseSetting("AUTH_BOOTSTRAP_ADMIN_SECRET", new string('s', 40));
        });
        using (factory)
        {
            var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
            Assert.Contains("AUTH_BOOTSTRAP_ADMIN_SECRET is no longer supported", e.ToString());
        }
    }
}
