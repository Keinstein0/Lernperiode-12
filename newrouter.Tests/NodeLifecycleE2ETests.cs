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

        // Registration fails when Auth Node is down
        client.DefaultRequestHeaders.Add("X-Registration-Token", "dev-registration-token");
        var regReq = new RegisterNodeRequest("b2-new", "http://b2-new:8080", null, null, new AgentCard { Name = "New", Description = "New" });
        var regResp = await client.PostAsJsonAsync("/nodes/register", regReq);
        Assert.Equal(HttpStatusCode.InternalServerError, regResp.StatusCode);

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
}
