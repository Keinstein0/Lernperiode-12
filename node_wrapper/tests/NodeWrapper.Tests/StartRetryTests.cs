using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

/// <summary>W2: a router that isn't up yet must not kill the wrapper.</summary>
public class StartRetryTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource StopCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => StopCalled.TrySetResult();
    }

    private static (RouterLifecycleHostedService Service, RouterLifecycleClient Lifecycle, FakeLifetime Lifetime, Func<int> Attempts)
        Start(Func<int, HttpResponseMessage> register)
    {
        var key = new TestEs256Key();
        var attempts = 0;
        var routerHttp = new HttpClient(new StubHttpMessageHandler(req => req.RequestUri!.AbsolutePath switch
        {
            "/.well-known/jwks.json" => StubHttpMessageHandler.JsonResponse(key.JwksJson),
            "/nodes/register" => register(++attempts),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        var upstreamHttp = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse("""{"name":"Coder"}""")));
        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://upstream.local",
            NodePublicUrl = "http://node:9000",
            NodeId = "b2",
            HeartbeatInterval = TimeSpan.FromHours(1),
            StartRetryDelay = TimeSpan.FromMilliseconds(10)
        };
        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, new JwksVerifier(routerHttp, cfg.RouterUrl), cfg,
            NullLogger<RouterLifecycleClient>.Instance);
        var lifetime = new FakeLifetime();
        var service = new RouterLifecycleHostedService(lifecycle, cfg, NullLogger<RouterLifecycleHostedService>.Instance, lifetime);
        return (service, lifecycle, lifetime, () => attempts);
    }

    [Fact]
    public async Task RouterNotUpYet_IsRetriedUntilRegistrationWorks()
    {
        var (service, lifecycle, lifetime, attempts) = Start(n => n <= 3
            ? throw new HttpRequestException("Connection refused (router:8080)")   // no answer at all
            : StubHttpMessageHandler.JsonResponse("""{"nodeId":"b2","token":"t","expiresAt":"2030-01-01T00:00:00Z"}"""));

        await service.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200 && !lifecycle.IsRegistered; i++) await Task.Delay(10);
        await service.StopAsync(CancellationToken.None);

        Assert.True(lifecycle.IsRegistered);
        Assert.Equal(4, attempts());
        Assert.False(lifetime.StopCalled.Task.IsCompleted);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]   // wrong registration token
    [InlineData(HttpStatusCode.BadRequest, false)]     // refused hostUrl
    [InlineData(HttpStatusCode.Conflict, false)]       // node id taken, no secret
    public void OnlyTransientFailuresAreRetried(HttpStatusCode status, bool transient)
    {
        Assert.Equal(transient, RouterLifecycleHostedService.IsTransient(new HttpRequestException("x", null, status)));
    }

    [Fact]
    public async Task WrongRegistrationToken_StopsTheWrapperWithExitCode1()
    {
        var (service, _, lifetime, attempts) = Start(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var before = Environment.ExitCode;
        try
        {
            await service.StartAsync(CancellationToken.None);
            await lifetime.StopCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, Environment.ExitCode);
            Assert.Equal(1, attempts());
        }
        finally
        {
            Environment.ExitCode = before;
            await service.StopAsync(CancellationToken.None);
        }
    }
}
