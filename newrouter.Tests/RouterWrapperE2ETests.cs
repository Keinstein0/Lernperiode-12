using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using newrouter.data;
using newrouter.models;
using newrouter.routes.httpNodeLifecycle;
using newrouter.services;
using NodeWrapper;

namespace newrouter.Tests;

/// <summary>
/// Full end-to-end tests from newrouter's point of view using real Kestrel HTTP servers:
/// real newrouter + real NodeWrapper + real mock native A2A servers (both "/" and "/a2a" RPC paths).
/// Only outbound auth_node HTTP calls on IAuthService are stubbed.
/// </summary>
public class RouterWrapperE2ETests
{
    [Fact]
    public async Task RouterAndWrapper_EndToEnd_SupportsRootAndSubpathMockA2AServers()
    {
        await using var router = await StartRouterAsync();
        await using var rootMock = await StartMockA2AServerAsync("Root Mock Agent", rpcPath: "/");
        await using var subpathMock = await StartMockA2AServerAsync("Subpath Mock Agent", rpcPath: "/a2a");

        await using var rootWrapper = await StartWrapperAsync(router.BaseUrl, rootMock.BaseUrl, "b2-root");
        await using var subpathWrapper = await StartWrapperAsync(router.BaseUrl, subpathMock.BaseUrl, "b2-subpath");

        await WaitUntilAsync(() => rootWrapper.Lifecycle.IsRegistered && subpathWrapper.Lifecycle.IsRegistered);

        // Router sees both nodes active with embedded AgentCards
        var activeNodes = router.Registry.GetActiveNodes();
        Assert.Contains(activeNodes, n => n.NodeId == "b2-root" && n.AgentCard.Name == "Root Mock Agent");
        Assert.Contains(activeNodes, n => n.NodeId == "b2-subpath" && n.AgentCard.Name == "Subpath Mock Agent");

        // Exercise full A2A operations from newrouter's A2AProxyService against BOTH wrapped mock servers
        var sendPayload = JsonSerializer.SerializeToElement(new
        {
            message = new { role = "user", parts = new[] { new { kind = "text", text = "hello a2a" } } }
        });

        foreach (var (nodeId, wrapper, mock) in new[]
        {
            ("b2-root", rootWrapper, rootMock),
            ("b2-subpath", subpathWrapper, subpathMock)
        })
        {
            var node = router.Registry.GetNode(nodeId)!;

            // 1. message/send
            var sendResult = await router.A2AProxy.SendMessageAsync(nodeId, node.HostUrl, sendPayload);
            var taskId = sendResult.GetProperty("id").GetString();
            Assert.False(string.IsNullOrWhiteSpace(taskId));
            Assert.Equal("COMPLETED", sendResult.GetProperty("status").GetProperty("state").GetString());

            // 2. tasks/get
            var getResult = await router.A2AProxy.GetTaskAsync(nodeId, node.HostUrl, taskId!, historyLength: 5);
            Assert.Equal(taskId, getResult.GetProperty("id").GetString());

            // 3. tasks/cancel
            var cancelResult = await router.A2AProxy.CancelTaskAsync(nodeId, node.HostUrl, taskId!);
            Assert.Equal("CANCELED", cancelResult.GetProperty("status").GetProperty("state").GetString());

            // 4. message/stream (real SSE streaming)
            var sseLines = new List<string>();
            await foreach (var line in router.A2AProxy.SendStreamingMessageAsync(nodeId, node.HostUrl, sendPayload))
            {
                sseLines.Add(line);
            }
            Assert.Contains(sseLines, l => l.Contains("WORKING"));
            Assert.Contains(sseLines, l => l.Contains("COMPLETED"));

            // Router's JWT must never leak to the underlying native A2A server
            Assert.False(mock.SawAnyAuthorizationHeader);
        }
    }

    [Fact]
    public async Task RouterAndWrapper_CrossNodeIsolation_RejectsUnauthNeighborAndHeartbeatTokens()
    {
        await using var router = await StartRouterAsync();
        await using var mockA = await StartMockA2AServerAsync("Node A", rpcPath: "/a2a");
        await using var mockB = await StartMockA2AServerAsync("Node B", rpcPath: "/a2a");

        await using var wrapperA = await StartWrapperAsync(router.BaseUrl, mockA.BaseUrl, "node-a");
        await using var wrapperB = await StartWrapperAsync(router.BaseUrl, mockB.BaseUrl, "node-b");

        await WaitUntilAsync(() => wrapperA.Lifecycle.IsRegistered && wrapperB.Lifecycle.IsRegistered);

        using var http = new HttpClient();
        const string rpcBody = """{"jsonrpc":"2.0","id":"1","method":"message/send","params":{}}""";

        // 1. Direct unauthenticated call to node-b -> 401
        using (var resp = await http.PostAsync(wrapperB.BaseUrl, new StringContent(rpcBody, Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 2. Router invoke token minted for node-a replayed against node-b -> 401
        var (tokenForA, _) = router.TokenService.IssueNodeInvokeToken("node-a");
        using (var req = new HttpRequestMessage(HttpMethod.Post, wrapperB.BaseUrl)
        {
            Content = new StringContent(rpcBody, Encoding.UTF8, "application/json")
        })
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenForA);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 3. node-a's heartbeat token replayed against node-a AND node-b A2A endpoints -> 401
        var hbTokenA = wrapperA.Lifecycle.CurrentToken!;
        foreach (var targetUrl in new[] { wrapperA.BaseUrl, wrapperB.BaseUrl })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, targetUrl)
            {
                Content = new StringContent(rpcBody, Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", hbTokenA);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Neither mock server should have received any rejected calls
        Assert.Equal(0, mockA.RpcCallCount);
        Assert.Equal(0, mockB.RpcCallCount);

        // 4. Legitimate Router call to node-b succeeds
        var nodeB = router.Registry.GetNode("node-b")!;
        var okResult = await router.A2AProxy.SendMessageAsync("node-b", nodeB.HostUrl, JsonSerializer.SerializeToElement(new { }));
        Assert.False(string.IsNullOrWhiteSpace(okResult.GetProperty("id").GetString()));
        Assert.Equal(1, mockB.RpcCallCount);
    }

    [Fact]
    public async Task RouterAndWrapper_ShortHeartbeatTtl_RenewsTokenAutomaticallyPastInitialExpiry()
    {
        // Heartbeat tokens expire in 2 seconds; wrapper heartbeats every 400ms
        await using var router = await StartRouterAsync(heartbeatTokenLifetimeSeconds: 2);
        await using var mock = await StartMockA2AServerAsync("Renew Agent", rpcPath: "/");
        await using var wrapper = await StartWrapperAsync(
            router.BaseUrl,
            mock.BaseUrl,
            "node-renew",
            heartbeatInterval: TimeSpan.FromMilliseconds(400));

        await WaitUntilAsync(() => wrapper.Lifecycle.IsRegistered);
        var initialToken = wrapper.Lifecycle.CurrentToken!;

        // Wait past the initial 2-second token lifetime
        await Task.Delay(TimeSpan.FromMilliseconds(2600));

        // Initial token must now be expired, yet wrapper rotated to a valid newer token
        Assert.False(router.TokenService.ValidateNodeHeartbeatToken(initialToken, "node-renew"));
        Assert.NotEqual(initialToken, wrapper.Lifecycle.CurrentToken);
        Assert.True(router.TokenService.ValidateNodeHeartbeatToken(wrapper.Lifecycle.CurrentToken!, "node-renew"));
        Assert.Equal(HeartbeatOutcome.Ok, await wrapper.Lifecycle.SendHeartbeatOnceAsync());

        // Evicting the node immediately stops renewal (404)
        Assert.True(router.Registry.EvictNode("node-renew"));
        Assert.Equal(HeartbeatOutcome.NotFound, await wrapper.Lifecycle.SendHeartbeatOnceAsync());
    }

    // ── Live Kestrel Test Hosts ──────────────────────────────────────────────

    private static async Task<RouterHost> StartRouterAsync(int? heartbeatTokenLifetimeSeconds = null)
    {
        var dbHelper = new TestDbHelper();
        var mockAuth = new Mock<IAuthService>();
        mockAuth.Setup(a => a.RegisterNodeAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? reqId, CancellationToken _) =>
                new RegisterAuthNodeResponse(string.IsNullOrWhiteSpace(reqId) ? $"node-{Guid.NewGuid():N}"[..12] : reqId, "unused-secret"));

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var cfgValues = new Dictionary<string, string?>
        {
            ["Database:Path"] = dbHelper.DbPath,
            ["RouterAuth:Issuer"] = "uniskv2-router",
            ["RouterAuth:RegistrationToken"] = "e2e-reg-token",
            ["RouterAuth:InvokeTokenLifetimeSeconds"] = "60",
            ["Registry:HeartbeatTimeoutSeconds"] = "90",
            ["Registry:AllowLoopbackHosts"] = "true"   // all test nodes run on 127.0.0.1
        };
        if (heartbeatTokenLifetimeSeconds.HasValue)
            cfgValues["RouterAuth:TokenLifetimeSeconds"] = heartbeatTokenLifetimeSeconds.Value.ToString();
        else
            cfgValues["RouterAuth:TokenLifetimeMinutes"] = "60";

        builder.Configuration.AddInMemoryCollection(cfgValues);

        builder.Services.AddSingleton<RouterDb>();
        builder.Services.AddSingleton<IRouterTokenService, RouterTokenService>();
        builder.Services.AddSingleton(mockAuth.Object);
        builder.Services.AddSingleton<INodeRegistryService, NodeRegistryService>();
        builder.Services.AddSingleton<IEmbeddingService, EmbeddingService>();
        builder.Services.AddSingleton<ITaskRoutingService, TaskRoutingService>();
        builder.Services.AddHttpClient<IA2AProxyService, A2AProxyService>();

        var app = builder.Build();
        app.MapNodeLifecycleEndpoints();
        await app.StartAsync();

        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new RouterHost(app, dbHelper, addr);
    }

    private static async Task<WrapperHost> StartWrapperAsync(
        string routerUrl,
        string upstreamUrl,
        string nodeId,
        TimeSpan? heartbeatInterval = null)
    {
        // Bind ephemeral port first by letting Kestrel pick 127.0.0.1:0, then initialize lifecycle with real bound URL
        var probeConfig = new WrapperConfig
        {
            RouterUrl = routerUrl,
            UpstreamA2AUrl = upstreamUrl,
            NodePublicUrl = "http://127.0.0.1:0",
            NodeId = nodeId,
            RegistrationToken = "e2e-reg-token",
            HeartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(10),
            WorkspaceModes = ["files"],
            Capabilities = ["a2a"]
        };

        // Pick a free loopback port so NodePublicUrl matches the wrapper's actual listening port
        int port;
        using (var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var publicUrl = $"http://127.0.0.1:{port}";
        var cfg = probeConfig with
        {
            ListenPort = port,
            NodePublicUrl = publicUrl
        };

        var app = WrapperHostFactory.CreateApp(cfg, listenUrlOverride: publicUrl);
        await app.StartAsync();
        return new WrapperHost(app, publicUrl);
    }

    private static async Task<MockA2AHost> StartMockA2AServerAsync(string name, string rpcPath)
    {
        var host = new MockA2AHost();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();

        app.MapGet("/.well-known/agent-card.json", async ctx =>
        {
            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            var url = rpcPath == "/" ? baseUrl : $"{baseUrl}{rpcPath}";
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                name,
                description = $"Mock A2A server mounted at {rpcPath}",
                url,
                version = "1.0.0",
                capabilities = new { streaming = true },
                skills = new[] { new { id = "echo", name = "Echo", description = "Echoes messages" } }
            }));
        });

        app.MapPost(rpcPath, async ctx =>
        {
            host.RecordCall(ctx.Request.Headers.ContainsKey("Authorization"));
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            var reqId = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : "1";
            var method = root.GetProperty("method").GetString();

            if (method == "message/stream")
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.WriteAsync($"data: {{\"jsonrpc\":\"2.0\",\"id\":\"{reqId}\",\"result\":{{\"taskId\":\"stream-1\",\"status\":{{\"state\":\"WORKING\"}}}}}}\n\n");
                await ctx.Response.Body.FlushAsync();
                await Task.Delay(20);
                await ctx.Response.WriteAsync($"data: {{\"jsonrpc\":\"2.0\",\"id\":\"{reqId}\",\"result\":{{\"taskId\":\"stream-1\",\"status\":{{\"state\":\"COMPLETED\"}}}}}}\n\n");
                await ctx.Response.Body.FlushAsync();
                return;
            }

            ctx.Response.ContentType = "application/json";
            object result = method switch
            {
                "message/send" => new { id = $"task-{Guid.NewGuid():N}"[..12], status = new { state = "COMPLETED" } },
                "tasks/get" => new { id = root.GetProperty("params").GetProperty("id").GetString(), status = new { state = "COMPLETED" } },
                "tasks/cancel" => new { id = root.GetProperty("params").GetProperty("id").GetString(), status = new { state = "CANCELED" } },
                _ => new { ok = true }
            };

            await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = reqId, result }));
        });

        await app.StartAsync();
        var addr = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        host.Attach(app, addr);
        return host;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException("Condition was not met within timeout.");
            await Task.Delay(50);
        }
    }

    private sealed class RouterHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TestDbHelper _dbHelper;
        public string BaseUrl { get; }
        public INodeRegistryService Registry => _app.Services.GetRequiredService<INodeRegistryService>();
        public IRouterTokenService TokenService => _app.Services.GetRequiredService<IRouterTokenService>();
        public IA2AProxyService A2AProxy => _app.Services.GetRequiredService<IA2AProxyService>();

        public RouterHost(WebApplication app, TestDbHelper dbHelper, string baseUrl)
        {
            _app = app;
            _dbHelper = dbHelper;
            BaseUrl = baseUrl;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _dbHelper.Dispose();
        }
    }

    private sealed class WrapperHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string BaseUrl { get; }
        public RouterLifecycleClient Lifecycle => _app.Services.GetRequiredService<RouterLifecycleClient>();

        public WrapperHost(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class MockA2AHost : IAsyncDisposable
    {
        private WebApplication? _app;
        private int _rpcCalls;
        private bool _sawAuth;

        public string BaseUrl { get; private set; } = "";
        public int RpcCallCount => Volatile.Read(ref _rpcCalls);
        public bool SawAnyAuthorizationHeader => Volatile.Read(ref _sawAuth);

        public void Attach(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public void RecordCall(bool hadAuthHeader)
        {
            Interlocked.Increment(ref _rpcCalls);
            if (hadAuthHeader) Volatile.Write(ref _sawAuth, true);
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
        }
    }
}
