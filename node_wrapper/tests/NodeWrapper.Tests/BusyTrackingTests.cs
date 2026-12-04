using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

/// <summary>W5: a node working on an async task reports Busy until the task ends.</summary>
public class BusyTrackingTests
{
    [Theory]
    [InlineData("submitted", true)]
    [InlineData("working", true)]
    [InlineData("TASK_STATE_WORKING", true)]
    [InlineData("completed", false)]
    [InlineData("TASK_STATE_FAILED", false)]
    [InlineData("input-required", false)]   // waiting for the caller, not working
    [InlineData(null, false)]
    public void RunningStates(string? state, bool running) =>
        Assert.Equal(running, RouterLifecycleClient.IsRunningState(state));

    [Fact]
    public async Task AnAsyncTask_KeepsTheNodeBusy_UntilTheUpstreamSaysItEnded()
    {
        var key = new TestEs256Key();
        var taskState = "working";
        var polls = new List<string>();
        var heartbeatStatuses = new List<int>();

        var routerHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            switch (req.RequestUri!.AbsolutePath)
            {
                case "/.well-known/jwks.json": return StubHttpMessageHandler.JsonResponse(key.JwksJson);
                case "/nodes/register": return StubHttpMessageHandler.JsonResponse("""{"nodeId":"b2","token":"t","expiresAt":"2030-01-01T00:00:00Z"}""");
                case "/nodes/heartbeat":
                    using (var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct)))
                        heartbeatStatuses.Add(doc.RootElement.GetProperty("status").GetInt32());
                    return StubHttpMessageHandler.JsonResponse("""{"ok":true,"lastSeen":"2030-01-01T00:00:00Z"}""");
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }));
        var upstreamHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/agent-card.json")
                return StubHttpMessageHandler.JsonResponse("""{"name":"Worker"}""");
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (body.Contains("tasks/get"))
            {
                polls.Add(req.Headers.TryGetValues("X-Upstream-Key", out var k) ? k.First() : "");
                return StubHttpMessageHandler.JsonResponse("{\"jsonrpc\":\"2.0\",\"id\":\"busy-check\",\"result\":{\"id\":\"task-7\",\"status\":{\"state\":\"" + taskState + "\"}}}");
            }
            // message/send answers at once with a task that keeps running in the background
            return StubHttpMessageHandler.JsonResponse("""{"jsonrpc":"2.0","id":"1","result":{"kind":"task","id":"task-7","status":{"state":"submitted"}}}""");
        }));

        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local", UpstreamA2AUrl = "http://upstream.local", NodePublicUrl = "http://b2:9000",
            NodeId = "b2", UpstreamAuthHeader = "X-Upstream-Key: k1"
        };
        using var verifier = new JwksVerifier(routerHttp, cfg.RouterUrl);
        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance);
        await lifecycle.InitializeAsync();
        var proxy = new A2AProxyHandler(upstreamHttp, verifier, lifecycle, cfg);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Headers.Authorization = $"Bearer {key.SignJwt(aud: "b2")}";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":"1","method":"message/send","params":{}}"""));
        ctx.Response.Body = new MemoryStream();
        await proxy.HandleProxyAsync(ctx);

        Assert.Equal(0, lifecycle.InFlightRequests);   // the request is over ...
        Assert.True(lifecycle.IsBusy);                 // ... but the task isn't

        await lifecycle.SendHeartbeatOnceAsync();      // upstream: still working
        taskState = "completed";
        await lifecycle.SendHeartbeatOnceAsync();      // upstream: done
        await lifecycle.SendHeartbeatOnceAsync();      // nothing left to ask about

        Assert.Equal([1, 0, 0], heartbeatStatuses);
        Assert.Equal(["k1", "k1"], polls);             // polled with the upstream auth, only while open
        Assert.False(lifecycle.IsBusy);
        key.Dispose();
    }

    [Fact]
    public void ATaskTheUpstreamNoLongerKnows_IsForgotten()
    {
        var lifecycle = new RouterLifecycleClient(new HttpClient(), new HttpClient(), new JwksVerifier(new HttpClient(), "http://r"),
            new WrapperConfig { RouterUrl = "http://r", UpstreamA2AUrl = "http://u", NodePublicUrl = "http://n" },
            NullLogger<RouterLifecycleClient>.Instance);
        lifecycle.ObserveTask("t", "working");
        Assert.True(lifecycle.IsBusy);
        lifecycle.ObserveTask("t", null);
        Assert.False(lifecycle.IsBusy);
    }
}
