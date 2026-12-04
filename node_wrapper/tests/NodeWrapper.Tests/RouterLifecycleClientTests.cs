using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

public class RouterLifecycleClientTests
{
    [Fact]
    public async Task ProbeUpstreamAgentCard_RetriesUntilReady_ExtractsRpcPath_AndRewritesUrl()
    {
        var attempts = 0;
        using var upstreamHttp = new HttpClient(new StubHttpMessageHandler(req =>
        {
            attempts++;
            if (attempts < 3)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            if (req.RequestUri!.AbsolutePath == "/.well-known/agent-card.json")
            {
                return StubHttpMessageHandler.JsonResponse("""
                    {
                      "name": "Docs Agent",
                      "description": "Looks up docs",
                      "url": "http://0.0.0.0:8080/a2a"
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var key = new TestEs256Key();
        using var routerHttp = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(key.JwksJson)));
        using var verifier = new JwksVerifier(routerHttp, "http://router.local");

        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8080",
            NodePublicUrl = "http://docs-wrapper:9000",
            UpstreamReadyTimeout = TimeSpan.FromSeconds(5)
        };

        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance);
        var card = await lifecycle.ProbeUpstreamAgentCardAsync();

        Assert.True(attempts >= 3);
        Assert.Equal("/a2a", lifecycle.UpstreamRpcPath);
        Assert.Equal("http://docs-wrapper:9000", card.GetProperty("url").GetString());
    }

    [Fact]
    public async Task ProbeUpstreamAgentCard_FallsBackToLegacyAgentJson()
    {
        using var upstreamHttp = new HttpClient(new StubHttpMessageHandler(req =>
            req.RequestUri!.AbsolutePath == "/.well-known/agent.json"
                ? StubHttpMessageHandler.JsonResponse("""{"name":"Legacy","url":"http://localhost:8000"}""")
                : new HttpResponseMessage(HttpStatusCode.NotFound)));

        using var key = new TestEs256Key();
        using var routerHttp = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(key.JwksJson)));
        using var verifier = new JwksVerifier(routerHttp, "http://router.local");

        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8000",
            NodePublicUrl = "http://legacy:9000",
            UpstreamReadyTimeout = TimeSpan.FromSeconds(5)
        };

        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance);
        var card = await lifecycle.ProbeUpstreamAgentCardAsync();

        Assert.Equal("/", lifecycle.UpstreamRpcPath);
        Assert.Equal("Legacy", card.GetProperty("name").GetString());
    }

    [Fact]
    public void NormalizeAgentCard_UpcastsV03CardWithMissingSkillTagsAndInterfaces_AndDetectsV10RpcPath()
    {
        using var v03Doc = JsonDocument.Parse("""
            {
              "name": "Third Party Agent",
              "url": "http://0.0.0.0:8080/a2a",
              "skills": [{ "id": "s1", "name": "Do Thing", "description": "Does a thing" }]
            }
            """);

        var normalized = RouterLifecycleClient.NormalizeAgentCard(
            v03Doc.RootElement, "http://wrapped:9000", rewriteUrl: true);

        Assert.Equal("http://wrapped:9000", normalized.GetProperty("url").GetString());
        var iface = normalized.GetProperty("supportedInterfaces")[0];
        Assert.Equal("http://wrapped:9000", iface.GetProperty("url").GetString());
        Assert.Equal("JSONRPC", iface.GetProperty("protocolBinding").GetString());
        Assert.Equal("1.0", iface.GetProperty("protocolVersion").GetString());
        Assert.Equal(JsonValueKind.Array, normalized.GetProperty("skills")[0].GetProperty("tags").ValueKind);

        using var v10Doc = JsonDocument.Parse("""
            {
              "name": "V1 Agent",
              "supportedInterfaces": [{ "url": "http://127.0.0.1:8080/rpc", "protocolBinding": "JSONRPC", "protocolVersion": "1.0" }]
            }
            """);
        Assert.Equal("/rpc", RouterLifecycleClient.ResolveUpstreamRpcPath(v10Doc.RootElement, null));
    }

    [Fact]
    public async Task RegisterAndHeartbeat_RotatesToken_ReportsBusyAndFree_AndHandlesEviction()
    {
        string? capturedRegToken = null;
        var seenHeartbeatStatuses = new List<int?>();
        var seenBearerTokens = new List<string?>();
        var hbCall = 0;

        using var routerHttp = new HttpClient(new StubHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/nodes/register")
            {
                capturedRegToken = req.Headers.TryGetValues("X-Registration-Token", out var vals) ? vals.First() : null;
                return StubHttpMessageHandler.JsonResponse("""
                    {"nodeId":"b2-coder","token":"tok-v1","expiresAt":"2030-01-01T00:00:00Z"}
                    """);
            }

            if (req.RequestUri!.AbsolutePath == "/nodes/heartbeat")
            {
                hbCall++;
                seenBearerTokens.Add(req.Headers.Authorization?.Parameter);
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(body);
                seenHeartbeatStatuses.Add(doc.RootElement.GetProperty("status").GetInt32());

                return hbCall switch
                {
                    1 => StubHttpMessageHandler.JsonResponse("""
                        {"ok":true,"lastSeen":"2030-01-01T00:00:00Z","token":"tok-v2","expiresAt":"2030-01-01T01:00:00Z"}
                        """),
                    2 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        using var upstreamHttp = new HttpClient(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        using var verifier = new JwksVerifier(routerHttp, "http://router.local");

        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8000",
            NodePublicUrl = "http://b2-coder:9000",
            NodeId = "b2-coder",
            RegistrationToken = "reg-secret"
        };

        var lifecycle = new RouterLifecycleClient(routerHttp, upstreamHttp, verifier, cfg, NullLogger<RouterLifecycleClient>.Instance);
        using var cardDoc = JsonDocument.Parse("""{"name":"Coder"}""");
        await lifecycle.RegisterAsync(cardDoc.RootElement.Clone());

        Assert.True(lifecycle.IsRegistered);
        Assert.Equal("reg-secret", capturedRegToken);
        Assert.Equal("tok-v1", lifecycle.CurrentToken);

        // Busy heartbeat rotates token to tok-v2
        lifecycle.IncrementInFlight();
        Assert.Equal(HeartbeatOutcome.Ok, await lifecycle.SendHeartbeatOnceAsync());
        Assert.Equal("tok-v2", lifecycle.CurrentToken);
        lifecycle.DecrementInFlight();

        // Transient 503 uses tok-v2 and reports Free (0) without losing token
        Assert.Equal(HeartbeatOutcome.TransientError, await lifecycle.SendHeartbeatOnceAsync());
        Assert.Equal("tok-v2", lifecycle.CurrentToken);

        // 404 reports NotFound (evicted)
        Assert.Equal(HeartbeatOutcome.NotFound, await lifecycle.SendHeartbeatOnceAsync());

        Assert.Equal(["tok-v1", "tok-v2", "tok-v2"], seenBearerTokens);
        Assert.Equal([1, 0, 0], seenHeartbeatStatuses);
    }
}
