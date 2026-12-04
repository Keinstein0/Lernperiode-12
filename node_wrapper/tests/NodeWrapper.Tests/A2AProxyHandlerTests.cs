using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

public class A2AProxyHandlerTests
{
    private static async Task<(A2AProxyHandler Proxy, RouterLifecycleClient Lifecycle, TestEs256Key Key)> CreateReadyProxyAsync(
        HttpMessageHandler upstreamHandler,
        string upstreamCardJson = """{"name":"Worker","url":"http://127.0.0.1:8000/a2a"}""",
        string? upstreamAuthHeader = null)
    {
        var key = new TestEs256Key();
        var routerHttp = new HttpClient(new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/jwks.json")
                return StubHttpMessageHandler.JsonResponse(key.JwksJson);
            if (req.RequestUri!.AbsolutePath == "/nodes/register")
                return StubHttpMessageHandler.JsonResponse("""{"nodeId":"b2-worker","token":"hb-tok","expiresAt":"2030-01-01T00:00:00Z"}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var upstreamHttp = new HttpClient(new StubHttpMessageHandler((req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/.well-known/agent-card.json")
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(upstreamCardJson));
            return ((Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)
                typeof(HttpMessageHandler)
                    .GetMethod("SendAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .CreateDelegate(typeof(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>), upstreamHandler))(req, ct);
        }));

        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8000",
            NodePublicUrl = "http://b2-worker:9000",
            NodeId = "b2-worker",
            UpstreamAuthHeader = upstreamAuthHeader
        };

        var verifier = new JwksVerifier(routerHttp, cfg.RouterUrl);
        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance);
        await lifecycle.InitializeAsync();
        var proxy = new A2AProxyHandler(upstreamHttp, verifier, lifecycle, cfg);
        return (proxy, lifecycle, key);
    }

    [Fact]
    public async Task Proxy_RejectsUnauthorizedAndNeighborTokens_WithoutCallingUpstream()
    {
        var upstreamCalled = false;
        var (proxy, _, key) = await CreateReadyProxyAsync(new StubHttpMessageHandler(_ =>
        {
            upstreamCalled = true;
            return StubHttpMessageHandler.JsonResponse("{}");
        }));

        using (key)
        {
            // No auth header -> 401
            var ctx1 = CreateContext("POST", "/", """{"jsonrpc":"2.0","method":"message/send"}""");
            await proxy.HandleProxyAsync(ctx1);
            Assert.Equal(401, ctx1.Response.StatusCode);

            // Neighbor node's JWT -> 401
            var ctx2 = CreateContext("POST", "/", """{"jsonrpc":"2.0","method":"message/send"}""",
                authHeader: $"Bearer {key.SignJwt(aud: "b2-neighbor")}");
            await proxy.HandleProxyAsync(ctx2);
            Assert.Equal(401, ctx2.Response.StatusCode);

            Assert.False(upstreamCalled);
        }
    }

    [Fact]
    public async Task Proxy_ValidRouterJwt_StripsRouterAuth_InjectsUpstreamAuth_AndRoutesToAdvertisedRpcPath()
    {
        string? seenPath = null;
        string? seenAuth = null;
        string? seenApiKey = null;
        string? seenBody = null;

        var (proxy, _, key) = await CreateReadyProxyAsync(
            new StubHttpMessageHandler(async (req, ct) =>
            {
                seenPath = req.RequestUri!.AbsolutePath;
                seenAuth = req.Headers.Authorization?.ToString();
                seenApiKey = req.Headers.TryGetValues("X-Upstream-Key", out var vals) ? vals.First() : null;
                seenBody = await req.Content!.ReadAsStringAsync(ct);
                return StubHttpMessageHandler.JsonResponse("""{"jsonrpc":"2.0","id":"1","result":{"id":"task-1"}}""");
            }),
            upstreamCardJson: """{"name":"Worker","url":"http://127.0.0.1:8000/a2a"}""",
            upstreamAuthHeader: "X-Upstream-Key: upstream-secret");

        using (key)
        {
            var jwt = key.SignJwt(aud: "b2-worker");
            var ctx = CreateContext("POST", "/", """{"jsonrpc":"2.0","id":"1","method":"message/send"}""",
                authHeader: $"Bearer {jwt}");

            await proxy.HandleProxyAsync(ctx);

            Assert.Equal(200, ctx.Response.StatusCode);
            Assert.Equal("/a2a", seenPath);
            Assert.Null(seenAuth); // Router JWT must never leak to upstream
            Assert.Equal("upstream-secret", seenApiKey);
            Assert.Contains("message/send", seenBody);

            ctx.Response.Body.Position = 0;
            var respBody = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            Assert.Contains("task-1", respBody);
        }
    }

    [Fact]
    public async Task Proxy_StreamsSseEventsIncrementallyWithoutBuffering()
    {
        var chunk1Arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChunk2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipe = new System.IO.Pipelines.Pipe();

        var (proxy, _, key) = await CreateReadyProxyAsync(new StubHttpMessageHandler(req =>
        {
            _ = Task.Run(async () =>
            {
                await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("data: {\"status\":\"WORKING\"}\n\n"));
                await pipe.Writer.FlushAsync();

                await releaseChunk2.Task.WaitAsync(TimeSpan.FromSeconds(5));

                await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("data: {\"status\":\"COMPLETED\"}\n\n"));
                await pipe.Writer.FlushAsync();
                await pipe.Writer.CompleteAsync();
            });

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(pipe.Reader.AsStream())
            };
            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return resp;
        }));

        using (key)
        {
            var jwt = key.SignJwt(aud: "b2-worker");
            var receivedChunks = new List<string>();
            var responseStream = new ObservingStream(bytes =>
            {
                receivedChunks.Add(Encoding.UTF8.GetString(bytes));
                chunk1Arrived.TrySetResult();
            });

            var ctx = CreateContext("POST", "/", """{"jsonrpc":"2.0","method":"message/stream"}""",
                authHeader: $"Bearer {jwt}",
                responseBody: responseStream);

            var proxyTask = proxy.HandleProxyAsync(ctx);

            // Chunk 1 must arrive BEFORE chunk 2 is released (proves unbuffered SSE streaming!)
            await chunk1Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(receivedChunks, c => c.Contains("WORKING"));

            releaseChunk2.SetResult();
            await proxyTask;

            Assert.Contains(receivedChunks, c => c.Contains("COMPLETED"));
        }
    }

    private static DefaultHttpContext CreateContext(
        string method,
        string path,
        string body,
        string? authHeader = null,
        Stream? responseBody = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Request.Body = new MemoryStream(bytes);
        ctx.Request.ContentLength = bytes.Length;
        if (authHeader is not null)
        {
            ctx.Request.Headers.Authorization = authHeader;
        }
        ctx.Response.Body = responseBody ?? new MemoryStream();
        return ctx;
    }

    private sealed class ObservingStream : Stream
    {
        private readonly Action<byte[]> _onWrite;
        public ObservingStream(Action<byte[]> onWrite) => _onWrite = onWrite;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _onWrite(buffer[offset..(offset + count)]);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _onWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }
    }
}
