namespace NodeWrapper.Tests;

public class JwksVerifierTests
{
    [Fact]
    public async Task ValidateInvokeToken_ValidToken_Succeeds()
    {
        using var key = new TestEs256Key();
        using var http = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(key.JwksJson)));
        using var verifier = new JwksVerifier(http, "http://router.local");

        await verifier.RefreshAsync();
        var jwt = key.SignJwt(aud: "b2-coder");

        var result = await verifier.ValidateInvokeTokenAsync($"Bearer {jwt}", "b2-coder");
        Assert.True(result.IsValid);
    }

    [Fact]
    public async Task ValidateInvokeToken_RejectsWrongAudience_WrongScope_Expired_AndTampered()
    {
        using var key = new TestEs256Key();
        using var http = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(key.JwksJson)));
        using var verifier = new JwksVerifier(http, "http://router.local");
        await verifier.RefreshAsync();

        // Neighbor node's invoke token replayed against b2-coder
        var neighborJwt = key.SignJwt(aud: "b2-neighbor");
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {neighborJwt}", "b2-coder")).IsValid);

        // Heartbeat token replayed as invoke token
        var heartbeatJwt = key.SignJwt(aud: "uniskv2-router", scope: "node:heartbeat", sub: "b2-coder");
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {heartbeatJwt}", "b2-coder")).IsValid);

        // Wrong issuer / wrong subject
        var wrongIss = key.SignJwt(aud: "b2-coder", iss: "evil-router");
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {wrongIss}", "b2-coder")).IsValid);
        var wrongSub = key.SignJwt(aud: "b2-coder", sub: "b2-neighbor");
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {wrongSub}", "b2-coder")).IsValid);

        // Expired token
        var expired = key.SignJwt(aud: "b2-coder", expiresInSeconds: -10);
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {expired}", "b2-coder")).IsValid);

        // Tampered signature
        var valid = key.SignJwt(aud: "b2-coder");
        Assert.False((await verifier.ValidateInvokeTokenAsync($"Bearer {valid}A", "b2-coder")).IsValid);

        // Missing header
        Assert.False((await verifier.ValidateInvokeTokenAsync(null, "b2-coder")).IsValid);
        Assert.False((await verifier.ValidateInvokeTokenAsync("Basic abc", "b2-coder")).IsValid);
    }

    [Fact]
    public async Task ValidateInvokeToken_UnknownKid_TriggersJwksRefresh()
    {
        using var key1 = new TestEs256Key("kid-old");
        using var key2 = new TestEs256Key("kid-new");
        var currentJwks = key1.JwksJson;
        var fetchCount = 0;

        using var http = new HttpClient(new StubHttpMessageHandler(_ =>
        {
            fetchCount++;
            return StubHttpMessageHandler.JsonResponse(currentJwks);
        }));
        using var verifier = new JwksVerifier(http, "http://router.local", refreshCooldown: TimeSpan.Zero);

        await verifier.RefreshAsync();
        Assert.Equal(1, fetchCount);

        // Router rotates to key2
        currentJwks = key2.JwksJson;
        var jwtFromNewKey = key2.SignJwt(aud: "b2-coder");

        var result = await verifier.ValidateInvokeTokenAsync($"Bearer {jwtFromNewKey}", "b2-coder");
        Assert.True(result.IsValid);
        Assert.Equal(2, fetchCount);
    }

    [Fact]
    public async Task ValidateInvokeToken_EachTokenWorksOnce_AReplayIsRejected()
    {
        using var key = new TestEs256Key();
        using var http = new HttpClient(new StubHttpMessageHandler(_ => StubHttpMessageHandler.JsonResponse(key.JwksJson)));
        using var verifier = new JwksVerifier(http, "http://router.local");

        var jwt = key.SignJwt(aud: "b2-coder");
        Assert.True((await verifier.ValidateInvokeTokenAsync($"Bearer {jwt}", "b2-coder")).IsValid);
        var replay = await verifier.ValidateInvokeTokenAsync($"Bearer {jwt}", "b2-coder");
        Assert.False(replay.IsValid);
        Assert.Contains("replay", replay.FailureReason);
        Assert.True((await verifier.ValidateInvokeTokenAsync($"Bearer {key.SignJwt(aud: "b2-coder")}", "b2-coder")).IsValid);
    }
}
