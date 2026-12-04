using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

/// <summary>Restarts: the wrapper keeps node id, router token and secret in STATE_FILE.</summary>
public class WrapperStateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"wrapper-state-{Guid.NewGuid():N}");
    private readonly TestEs256Key _key = new();

    public void Dispose()
    {
        _key.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private string StatePath => Path.Combine(_dir, "state.json");

    private WrapperConfig Config(string routerUrl = "http://router.local", string? nodeId = "b2-coder") => new()
    {
        RouterUrl = routerUrl,
        UpstreamA2AUrl = "http://upstream.local",
        NodePublicUrl = "http://b2-coder:9000",
        NodeId = nodeId,
        RegistrationToken = "reg-secret",
        StateFile = StatePath
    };

    /// <summary>A fake router: records register/heartbeat calls and answers as told.</summary>
    private sealed class FakeRouter
    {
        public readonly List<JsonElement> Registrations = [];
        public readonly List<string?> HeartbeatTokens = [];
        public HttpStatusCode HeartbeatStatus = HttpStatusCode.OK;
        public string ValidSecret = "sk_first";
        public int Issued;
    }

    private (RouterLifecycleClient Client, HttpClient Router, HttpClient Upstream, JwksVerifier Verifier) Wrapper(FakeRouter router, WrapperConfig cfg)
    {
        var routerHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/.well-known/jwks.json":
                    return StubHttpMessageHandler.JsonResponse(_key.JwksJson);
                case "/nodes/register":
                {
                    using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                    var body = doc.RootElement.Clone();
                    router.Registrations.Add(body);
                    var secret = body.TryGetProperty("secret", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                    if (secret is not null && secret != router.ValidSecret)
                        return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                    var token = $"tok-{++router.Issued}";
                    var secretJson = secret is null ? $",\"secret\":\"{router.ValidSecret}\"" : "";
                    return StubHttpMessageHandler.JsonResponse(
                        $"{{\"nodeId\":\"b2-coder\",\"token\":\"{token}\",\"expiresAt\":\"2030-01-01T00:00:00Z\"{secretJson}}}");
                }
                case "/nodes/heartbeat":
                    router.HeartbeatTokens.Add(req.Headers.Authorization?.Parameter);
                    return router.HeartbeatStatus == HttpStatusCode.OK
                        ? StubHttpMessageHandler.JsonResponse($"{{\"ok\":true,\"lastSeen\":\"2030-01-01T00:00:00Z\",\"token\":\"tok-{++router.Issued}\",\"expiresAt\":\"2030-01-01T00:00:00Z\"}}")
                        : new HttpResponseMessage(router.HeartbeatStatus);
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }));
        var upstreamHttp = new HttpClient(new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.JsonResponse("""{"name":"Coder","url":"http://upstream.local/"}""")));
        var verifier = new JwksVerifier(routerHttp, cfg.RouterUrl);
        return (new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance),
                routerHttp, upstreamHttp, verifier);
    }

    [Fact]
    public async Task FirstStart_RegistersAndSavesTheSecret_ReadableOnlyByTheOwner()
    {
        var router = new FakeRouter();
        var (wrapper, r, u, v) = Wrapper(router, Config());
        using (r) using (u) using (v)
        {
            await wrapper.InitializeAsync();
        }

        Assert.Single(router.Registrations);
        Assert.False(router.Registrations[0].TryGetProperty("secret", out var s) && s.ValueKind == JsonValueKind.String);
        var saved = JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement;
        Assert.Equal("b2-coder", saved.GetProperty("nodeId").GetString());
        Assert.Equal("tok-1", saved.GetProperty("token").GetString());
        Assert.Equal("sk_first", saved.GetProperty("secret").GetString());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StatePath));
        }
    }

    [Fact]
    public async Task Restart_ResumesWithTheSavedToken_WithoutRegisteringAgain()
    {
        var router = new FakeRouter();
        var (first, r1, u1, v1) = Wrapper(router, Config());
        using (r1) using (u1) using (v1) await first.InitializeAsync();

        var (restarted, r2, u2, v2) = Wrapper(router, Config());
        using (r2) using (u2) using (v2) await restarted.InitializeAsync();

        Assert.Single(router.Registrations);                 // no second registration -> no 409
        Assert.Equal(["tok-1"], router.HeartbeatTokens);     // the saved token
        Assert.True(restarted.IsRegistered);
        Assert.Equal("tok-2", restarted.CurrentToken);       // renewed by that heartbeat
    }

    [Fact]
    public async Task Restart_AfterTheRouterRejectsTheToken_ReRegistersWithTheSecret()
    {
        var router = new FakeRouter();
        var (first, r1, u1, v1) = Wrapper(router, Config());
        using (r1) using (u1) using (v1) await first.InitializeAsync();

        router.HeartbeatStatus = HttpStatusCode.Unauthorized;   // e.g. a new router signing key
        var (restarted, r2, u2, v2) = Wrapper(router, Config());
        using (r2) using (u2) using (v2) await restarted.InitializeAsync();

        Assert.Equal(2, router.Registrations.Count);
        Assert.Equal("sk_first", router.Registrations[1].GetProperty("secret").GetString());
        Assert.Equal("b2-coder", router.Registrations[1].GetProperty("nodeId").GetString());
        Assert.True(restarted.IsRegistered);
    }

    [Fact]
    public async Task RejectedSecret_RegistersAsANewNode()
    {
        var router = new FakeRouter();
        var (first, r1, u1, v1) = Wrapper(router, Config());
        using (r1) using (u1) using (v1) await first.InitializeAsync();

        router.HeartbeatStatus = HttpStatusCode.NotFound;   // an admin deleted the node ...
        router.ValidSecret = "sk_new";                       // ... so its old secret is worthless
        var (restarted, r2, u2, v2) = Wrapper(router, Config());
        using (r2) using (u2) using (v2) await restarted.InitializeAsync();

        Assert.Equal(3, router.Registrations.Count);   // fresh, with old secret (401), fresh again
        Assert.False(router.Registrations[2].TryGetProperty("secret", out var s) && s.ValueKind == JsonValueKind.String);
        Assert.Equal("sk_new", JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement.GetProperty("secret").GetString());
    }

    [Fact]
    public async Task StateOfAnotherRouterOrNode_IsIgnored()
    {
        var router = new FakeRouter();
        var (first, r1, u1, v1) = Wrapper(router, Config());
        using (r1) using (u1) using (v1) await first.InitializeAsync();

        var (other, r2, u2, v2) = Wrapper(router, Config(nodeId: "someone-else"));
        using (r2) using (u2) using (v2)
        {
            Assert.False(other.LoadState());
        }

        var (elsewhere, r3, u3, v3) = Wrapper(router, Config(routerUrl: "http://other-router.local"));
        using (r3) using (u3) using (v3)
        {
            Assert.False(elsewhere.LoadState());
        }
    }

    [Fact]
    public async Task WithoutANodeId_TheAssignedIdIsReused_InsteadOfRegisteringANewNode()
    {
        var router = new FakeRouter();
        var (first, r1, u1, v1) = Wrapper(router, Config(nodeId: null));
        using (r1) using (u1) using (v1) await first.InitializeAsync();
        Assert.Equal(JsonValueKind.Null, router.Registrations[0].GetProperty("nodeId").ValueKind);   // router assigns one

        var (restarted, r2, u2, v2) = Wrapper(router, Config(nodeId: null));
        using (r2) using (u2) using (v2) await restarted.InitializeAsync();
        Assert.Single(router.Registrations);                       // resumed, no new node
        Assert.Equal("b2-coder", restarted.NodeId);

        router.HeartbeatStatus = HttpStatusCode.Unauthorized;      // and when it must re-register ...
        var (again, r3, u3, v3) = Wrapper(router, Config(nodeId: null));
        using (r3) using (u3) using (v3) await again.InitializeAsync();
        Assert.Equal("b2-coder", router.Registrations[1].GetProperty("nodeId").GetString());   // ... it keeps its id
        Assert.Equal("sk_first", router.Registrations[1].GetProperty("secret").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]   // e.g. a new router key
    [InlineData(HttpStatusCode.NotFound)]       // e.g. the router lost its database
    public async Task WhileRunning_ARejectedHeartbeat_LeadsToReRegistration_NotAZombie(HttpStatusCode rejection)
    {
        var router = new FakeRouter();
        var cfg = Config() with { HeartbeatInterval = TimeSpan.FromMilliseconds(30) };
        var (wrapper, r, u, v) = Wrapper(router, cfg);
        var lifetime = new StubLifetime();
        var service = new RouterLifecycleHostedService(wrapper, cfg, NullLogger<RouterLifecycleHostedService>.Instance, lifetime);
        using (r) using (u) using (v)
        {
            await service.StartAsync(CancellationToken.None);
            await WaitAsync(() => router.HeartbeatTokens.Count >= 1);

            router.HeartbeatStatus = rejection;
            await WaitAsync(() => router.Registrations.Count >= 2);
            router.HeartbeatStatus = HttpStatusCode.OK;
            var beats = router.HeartbeatTokens.Count;
            await WaitAsync(() => router.HeartbeatTokens.Count > beats + 1);   // heartbeating again
            await service.StopAsync(CancellationToken.None);
        }

        Assert.Equal("sk_first", router.Registrations[1].GetProperty("secret").GetString());
        Assert.True(wrapper.IsRegistered);
        Assert.False(lifetime.Stopped);
    }

    [Fact]
    public void MarkUnregistered_StopsServing()
    {
        var (wrapper, r, u, v) = Wrapper(new FakeRouter(), Config());
        using (r) using (u) using (v)
        {
            wrapper.InitializeAsync().GetAwaiter().GetResult();
            Assert.True(wrapper.IsRegistered);
            wrapper.MarkUnregistered();
            Assert.False(wrapper.IsRegistered);   // proxy and /healthz answer 503 while unregistered
        }
    }

    private sealed class StubLifetime : Microsoft.Extensions.Hosting.IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not met in time");
    }
}
