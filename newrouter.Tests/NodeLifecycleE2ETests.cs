using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using A2A;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using newrouter.models;
using newrouter.services;

namespace newrouter.Tests;

public class NodeLifecycleE2ETests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public NodeLifecycleE2ETests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task RegisterAndHeartbeat_HappyPath_RenewsToken_AndRejectsSpoof()
    {
        var mockAuth = new Mock<IAuthService>();
        mockAuth.Setup(a => a.RegisterNodeAsync("b2-e2e", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisterAuthNodeResponse("b2-e2e", "one-time-secret"));

        using var testDb = new TestDbHelper();
        using var client = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(mockAuth.Object);
            });
        }).CreateClient();

        // 0. Public JWKS endpoint is reachable without auth
        var jwksResp = await client.GetAsync("/.well-known/jwks.json");
        Assert.Equal(HttpStatusCode.OK, jwksResp.StatusCode);
        var jwksDoc = await jwksResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("EC", jwksDoc.GetProperty("keys")[0].GetProperty("kty").GetString());

        // 1. Register (with registration token)
        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
        var regReq = new RegisterNodeRequest(
            "b2-e2e",
            "http://b2-e2e:8080",
            ["git"],
            ["files"],
            new AgentCard { Name = "B2 E2E", Description = "E2E worker" });

        var regResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.OK, regResp.StatusCode);

        // Duplicate NodeId -> 409 Conflict
        var dupResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);

        var regBody = await regResp.Content.ReadFromJsonAsync<RegisterNodeResponse>();
        Assert.NotNull(regBody);
        Assert.Equal("b2-e2e", regBody.NodeId);
        Assert.Equal(3, regBody.Token.Split('.').Length);

        // 2. Heartbeat with valid token -> returns renewed token
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", regBody.Token);
        var hbResp = await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-e2e", NodeStatus.Busy));
        Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
        var hbBody = await hbResp.Content.ReadFromJsonAsync<HeartbeatResponse>();
        Assert.NotNull(hbBody);
        Assert.True(hbBody.Ok);
        Assert.False(string.IsNullOrWhiteSpace(hbBody.Token));
        Assert.NotEqual(regBody.Token, hbBody.Token);
        Assert.NotNull(hbBody.ExpiresAt);

        // 2b. Subsequent heartbeat with the renewed token succeeds
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hbBody.Token);
        var hbResp2 = await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-e2e", NodeStatus.Free));
        Assert.Equal(HttpStatusCode.OK, hbResp2.StatusCode);

        // 3. Spoofed heartbeat for another node_id -> 401 Unauthorized
        var spoofResp = await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-other", NodeStatus.Free));
        Assert.Equal(HttpStatusCode.Unauthorized, spoofResp.StatusCode);
    }

    [Fact]
    public async Task EvictedNode_HeartbeatReturnsNotFound_AndDoesNotRenewToken()
    {
        var mockAuth = new Mock<IAuthService>();
        mockAuth.Setup(a => a.RegisterNodeAsync("b2-evict", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisterAuthNodeResponse("b2-evict", "secret"));

        using var testDb = new TestDbHelper();
        using var customFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(mockAuth.Object);
            });
        });
        using var client = customFactory.CreateClient();

        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
        var regResp = await client.PostAsJsonAsync("/nodes/register", new RegisterNodeRequest(
            "b2-evict", "http://b2-evict:8080", null, null, new AgentCard { Name = "Evictable", Description = "Test" }));
        var regBody = await regResp.Content.ReadFromJsonAsync<RegisterNodeResponse>();
        Assert.NotNull(regBody);

        // Evict node from registry
        var registry = customFactory.Services.GetRequiredService<INodeRegistryService>();
        Assert.True(registry.EvictNode("b2-evict"));

        // Heartbeat should now fail with 404
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", regBody.Token);
        var hbResp = await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-evict", NodeStatus.Free));
        Assert.Equal(HttpStatusCode.NotFound, hbResp.StatusCode);
    }

    [Fact]
    public async Task AuthNodeDown_HeartbeatStillSucceeds_ForRegisteredNode()
    {
        var mockAuth = new Mock<IAuthService>();
        mockAuth.Setup(a => a.RegisterNodeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Auth node unreachable", null, HttpStatusCode.ServiceUnavailable));

        using var testDb = new TestDbHelper();
        using var customFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(mockAuth.Object);
            });
        });
        using var client = customFactory.CreateClient();

        // Pre-seed registry with an already-registered node & mint real router heartbeat token
        var registry = customFactory.Services.GetRequiredService<INodeRegistryService>();
        registry.UpsertNode(new NodeModel
        {
            NodeId = "b2-existing",
            HostUrl = "http://b2-existing:8080",
            AgentCard = new AgentCard { Name = "Existing", Description = "Already registered" }
        });
        var tokenService = customFactory.Services.GetRequiredService<IRouterTokenService>();
        var (existingToken, _) = tokenService.IssueNodeHeartbeatToken("b2-existing");

        // Registration fails when Auth Node is down: 503, so nodes know to retry
        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
        var regReq = new RegisterNodeRequest("b2-new", "http://b2-new:8080", null, null, new AgentCard { Name = "New", Description = "New" });
        var regResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, regResp.StatusCode);

        // Heartbeat for existing node still succeeds
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", existingToken);
        var hbResp = await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-existing", NodeStatus.Free));
        Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);
    }

    [Fact]
    public async Task Register_MissingOrInvalidRegistrationToken_ReturnsUnauthorized()
    {
        using var testDb = new TestDbHelper();
        using var client = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
        }).CreateClient();
        var regReq = new RegisterNodeRequest("b2-unauth", "http://b2-unauth:8080", null, null, new AgentCard { Name = "Unauth", Description = "Unauth" });

        var missingResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.Unauthorized, missingResp.StatusCode);

        client.DefaultRequestHeaders.Add("X-Registration-Token", "wrong-token");
        var wrongResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResp.StatusCode);
    }

    [Fact]
    public async Task RegisteredNodePersistsAcrossRouterRestart()
    {
        var mockAuth = new Mock<IAuthService>();
        mockAuth.Setup(a => a.RegisterNodeAsync("b2-restart", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RegisterAuthNodeResponse("b2-restart", "secret"));

        using var testDb = new TestDbHelper();
        var regReq = new RegisterNodeRequest(
            "b2-restart",
            "http://b2-restart:8080",
            ["git"],
            ["files"],
            new AgentCard { Name = "B2 Restart", Description = "Persists across restarts" });

        string initialToken;
        // First router instance registers the node
        using (var factory1 = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(mockAuth.Object);
            });
        }))
        using (var client1 = factory1.CreateClient())
        {
            client1.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
            var regResp = await client1.PostAsJsonAsync("/nodes/register", regReq);
            Assert.Equal(HttpStatusCode.OK, regResp.StatusCode);
            var regBody = await regResp.Content.ReadFromJsonAsync<RegisterNodeResponse>();
            Assert.NotNull(regBody);
            initialToken = regBody.Token;
        }

        // Second router instance boots against the same SQLite DB file & persisted signing key
        using (var factory2 = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", testDb.DbPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(mockAuth.Object);
            });
        }))
        using (var client2 = factory2.CreateClient())
        {
            // Heartbeat succeeds without re-registering using the pre-restart token
            client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", initialToken);
            var hbResp = await client2.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-restart", NodeStatus.Busy));
            Assert.Equal(HttpStatusCode.OK, hbResp.StatusCode);

            // Re-registering the same node ID still returns 409 Conflict
            client2.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
            var dupResp = await client2.PostAsJsonAsync("/nodes/register", regReq);
            Assert.Equal(HttpStatusCode.Conflict, dupResp.StatusCode);
        }
    }

    private (HttpClient Client, WebApplicationFactory<Program> Factory) RouterWith(Mock<IAuthService> auth, TestDbHelper db, string? signingKeyPath = null)
    {
        var factory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Database:Path", db.DbPath);
            if (signingKeyPath is not null) builder.UseSetting("RouterAuth:PrivateKeyPath", signingKeyPath);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuthService>();
                services.AddSingleton(auth.Object);
            });
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
        return (client, factory);
    }

    private static Mock<IAuthService> AuthWithNode(string nodeId, string secret)
    {
        var auth = new Mock<IAuthService>();
        var registered = false;
        auth.Setup(a => a.RegisterNodeAsync(nodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (registered) throw new HttpRequestException("exists", null, HttpStatusCode.Conflict);
                registered = true;
                return new RegisterAuthNodeResponse(nodeId, secret);
            });
        auth.Setup(a => a.LoginNodeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, string s, CancellationToken _) =>
                registered && id == nodeId && s == secret
                    ? new AuthLoginResponse("at_x", DateTimeOffset.UtcNow.AddMinutes(15))
                    : throw new HttpRequestException("bad secret", null, HttpStatusCode.Unauthorized));
        return auth;
    }

    private static RegisterNodeRequest Reg(string id, string host, string? secret = null) =>
        new(id, host, null, null, new AgentCard { Name = id, Description = "re-registration test" }, secret);

    [Fact]
    public async Task Registration_HandsTheNodeItsSecret_OnlyTheFirstTime()
    {
        var auth = AuthWithNode("b2-sec", "sk_one");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;

        var first = await (await client.PostAsJsonAsync("/nodes/register", Reg("b2-sec", "http://a:1"))).Content.ReadFromJsonAsync<RegisterNodeResponse>();
        Assert.Equal("sk_one", first!.Secret);

        var again = await client.PostAsJsonAsync("/nodes/register", Reg("b2-sec", "http://a:1", "sk_one"));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Null((await again.Content.ReadFromJsonAsync<RegisterNodeResponse>())!.Secret);
    }

    [Fact]
    public async Task ReRegistration_WithTheSecret_UpdatesTheNodeAndIssuesAWorkingToken()
    {
        var auth = AuthWithNode("b2-re", "sk_re");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-re", "http://old:1"))).StatusCode);

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-re", "http://new:1"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-re", "http://new:1", "sk_wrong"))).StatusCode);

        var ok = await client.PostAsJsonAsync("/nodes/register", Reg("b2-re", "http://new:1", "sk_re"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await ok.Content.ReadFromJsonAsync<RegisterNodeResponse>();
        Assert.Equal("http://new:1", factory.Services.GetRequiredService<INodeRegistryService>().GetNode("b2-re")!.HostUrl);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body!.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-re", NodeStatus.Free))).StatusCode);
    }

    [Fact]
    public async Task ReRegistration_RecoversAfterTheRouterLostItsKeyAndItsDatabase()
    {
        var auth = AuthWithNode("b2-lost", "sk_lost");
        string oldToken;
        using (var db1 = new TestDbHelper())
        {
            var (client1, factory1) = RouterWith(auth, db1);
            using var _ = factory1;
            oldToken = (await (await client1.PostAsJsonAsync("/nodes/register", Reg("b2-lost", "http://n:1"))).Content
                .ReadFromJsonAsync<RegisterNodeResponse>())!.Token;
        }

        // A new router: new database, new signing key. The auth node still knows the node.
        using var db2 = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db2, Path.Combine(Path.GetTempPath(), $"key-{Guid.NewGuid():N}.pem"));
        using var __ = factory;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
        Assert.NotEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-lost", NodeStatus.Free))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-lost", "http://n:1"))).StatusCode);

        var back = await client.PostAsJsonAsync("/nodes/register", Reg("b2-lost", "http://n:1", "sk_lost"));
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await back.Content.ReadFromJsonAsync<RegisterNodeResponse>())!.Token);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/heartbeat", new HeartbeatRequest("b2-lost", NodeStatus.Free))).StatusCode);
    }

    [Fact]
    public async Task Heartbeat_RenewedTokenReplacesTheOldOne_AndReRegistrationRevokesBoth()
    {
        var auth = AuthWithNode("b2-rot", "sk_rot");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;

        async Task<HttpResponseMessage> Beat(string token)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/nodes/heartbeat")
            {
                Content = JsonContent.Create(new HeartbeatRequest("b2-rot", NodeStatus.Free))
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(req);
        }

        var t0 = (await (await client.PostAsJsonAsync("/nodes/register", Reg("b2-rot", "http://n:1"))).Content.ReadFromJsonAsync<RegisterNodeResponse>())!.Token;
        var r1 = await Beat(t0);
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        var t1 = (await r1.Content.ReadFromJsonAsync<HeartbeatResponse>())!.Token!;

        Assert.Equal(HttpStatusCode.Unauthorized, (await Beat(t0)).StatusCode);   // the old token is dead
        var r2 = await Beat(t1);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        var t2 = (await r2.Content.ReadFromJsonAsync<HeartbeatResponse>())!.Token!;

        // re-registering (e.g. the real node after noticing a stolen token) kills the whole chain
        var t3 = (await (await client.PostAsJsonAsync("/nodes/register", Reg("b2-rot", "http://n:1", "sk_rot"))).Content.ReadFromJsonAsync<RegisterNodeResponse>())!.Token;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Beat(t2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Beat(t3)).StatusCode);
    }

    [Fact]
    public void NodeHttpClient_HasATimeoutAndAResponseSizeLimit()
    {
        using var db = new TestDbHelper();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Database:Path", db.DbPath);
            b.UseSetting("A2A:TimeoutSeconds", "7");
            b.UseSetting("A2A:MaxResponseBytes", "12345");
        });
        var http = factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IA2AProxyService));

        Assert.Equal(TimeSpan.FromSeconds(7), http.Timeout);
        Assert.Equal(12345, http.MaxResponseContentBufferSize);
    }

    [Fact]
    public async Task Registration_LargerThanTheLimit_IsRefusedWith413()
    {
        var auth = AuthWithNode("b2-big", "sk");
        using var db = new TestDbHelper();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Database:Path", db.DbPath);
            b.UseSetting("Registry:MaxRegistrationBytes", "20000");
            b.ConfigureServices(s => { s.RemoveAll<IAuthService>(); s.AddSingleton(auth.Object); });
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");

        var big = Reg("b2-big", "http://n:1") with { AgentCard = new AgentCard { Name = "b2-big", Description = new string('x', 50_000) } };
        using var content = new StringContent(JsonSerializer.Serialize(big, new JsonSerializerOptions(JsonSerializerDefaults.Web)), System.Text.Encoding.UTF8, "application/json");
        var resp = await client.PostAsync("/nodes/register", content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, resp.StatusCode);
        auth.Verify(a => a.RegisterNodeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-big", "http://n:1"))).StatusCode);
    }

    [Theory]
    [InlineData("""{"nodeId":"bad id!","hostUrl":"http://n:1","agentCard":{"name":"x","description":"x"}}""")]
    [InlineData("""{"nodeId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","hostUrl":"http://n:1","agentCard":{"name":"x","description":"x"}}""")]
    [InlineData("""{"nodeId":"ok-id","agentCard":{"name":"x","description":"x"}}""")]          // no hostUrl
    [InlineData("""{"nodeId":"ok-id","hostUrl":"http://n:1"}""")]                              // no agentCard
    [InlineData("""{"nodeId":"ok-id","hostUrl":"http://n:1","agentCard":{"description":"x"}}""")] // card without name
    public async Task InvalidRegistrations_Get400_AndCreateNoIdentity(string body)
    {
        var auth = AuthWithNode("ok-id", "sk");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;

        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var resp = await client.PostAsync("/nodes/register", content);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        auth.Verify(a => a.RegisterNodeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFailedRegistration_DoesNotBurnTheNodeId()
    {
        var auth = AuthWithNode("b2-retry", "sk_retry");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;

        using var bad = new StringContent("""{"nodeId":"b2-retry","agentCard":{"name":"x"}}""", System.Text.Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/nodes/register", bad)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-retry", "http://n:1"))).StatusCode);
    }

    [Fact]
    public async Task AuthNodeRefusingTheId_Gives400_Not500()
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(a => a.RegisterNodeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad id", null, HttpStatusCode.BadRequest));
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/nodes/register", Reg("b2-x", "http://n:1"))).StatusCode);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(-5)]
    [InlineData(3)]
    public async Task Heartbeat_WithAStatusOutsideTheEnum_Is400_AndChangesNothing(int status)
    {
        var auth = AuthWithNode("b2-st", "sk");
        using var db = new TestDbHelper();
        var (client, factory) = RouterWith(auth, db);
        using var _ = factory;
        var token = (await (await client.PostAsJsonAsync("/nodes/register", Reg("b2-st", "http://n:1"))).Content.ReadFromJsonAsync<RegisterNodeResponse>())!.Token;

        using var req = new HttpRequestMessage(HttpMethod.Post, "/nodes/heartbeat")
        {
            Content = new StringContent($"{{\"nodeId\":\"b2-st\",\"status\":{status}}}", System.Text.Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(req)).StatusCode);
        Assert.Equal(NodeStatus.Free, factory.Services.GetRequiredService<INodeRegistryService>().GetNode("b2-st")!.Status);
    }

    [Theory]
    [InlineData("https://evil.example", null, true)]                                // unknown page
    [InlineData("http://localhost", null, true)]                                    // DNS rebinding looks like this too
    [InlineData("https://unisk.example", "https://unisk.example", false)]          // configured frontend
    [InlineData("https://unisk.example/", "https://a.example, https://unisk.example", false)]
    [InlineData(null, null, false)]                                                 // CLI / Postman: no Origin
    public async Task Mcp_RefusesBrowserRequestsFromUnlistedOrigins(string? origin, string? allowed, bool refused)
    {
        using var db = new TestDbHelper();
        using var factory = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Database:Path", db.DbPath);
            if (allowed is not null) b.UseSetting("Mcp:AllowedOrigins", allowed);
        });
        var client = factory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
                System.Text.Encoding.UTF8, "application/json")
        };
        req.Headers.Accept.ParseAdd("application/json");
        req.Headers.Accept.ParseAdd("text/event-stream");
        if (origin is not null) req.Headers.Add("Origin", origin);

        var resp = await client.SendAsync(req);
        Assert.Equal(refused, resp.StatusCode == HttpStatusCode.Forbidden);
    }
}
