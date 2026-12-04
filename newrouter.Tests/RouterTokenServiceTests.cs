using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using newrouter.services;

namespace newrouter.Tests;

public class RouterTokenServiceTests
{
    private static RouterTokenService CreateService(
        int? tokenLifetimeMinutes = 60,
        int? tokenLifetimeSeconds = null,
        int invokeLifetimeSeconds = 60,
        string? privateKeyPath = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["RouterAuth:Issuer"] = "uniskv2-router",
            ["RouterAuth:InvokeTokenLifetimeSeconds"] = invokeLifetimeSeconds.ToString()
        };

        if (tokenLifetimeMinutes.HasValue)
            values["RouterAuth:TokenLifetimeMinutes"] = tokenLifetimeMinutes.Value.ToString();
        if (tokenLifetimeSeconds.HasValue)
            values["RouterAuth:TokenLifetimeSeconds"] = tokenLifetimeSeconds.Value.ToString();
        if (privateKeyPath is not null)
            values["RouterAuth:PrivateKeyPath"] = privateKeyPath;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        return new RouterTokenService(config);
    }

    [Fact]
    public void HeartbeatToken_ValidForOwner_RejectedForOtherOrTampered()
    {
        using var svc = CreateService();
        var (token, _) = svc.IssueNodeHeartbeatToken("b2-coder");

        Assert.True(svc.ValidateNodeHeartbeatToken(token, "b2-coder"));
        Assert.False(svc.ValidateNodeHeartbeatToken(token, "b2-other"));
        Assert.False(svc.ValidateNodeHeartbeatToken(token + "x", "b2-coder"));
        Assert.False(svc.ValidateNodeHeartbeatToken("not.a.jwt", "b2-coder"));
    }

    [Fact]
    public void HeartbeatToken_Expired_IsRejected()
    {
        using var svc = CreateService(tokenLifetimeMinutes: null, tokenLifetimeSeconds: -5);
        var (token, _) = svc.IssueNodeHeartbeatToken("b2-coder");

        Assert.False(svc.ValidateNodeHeartbeatToken(token, "b2-coder"));
    }

    [Fact]
    public void InvokeToken_CannotBeUsedAsHeartbeatToken()
    {
        using var svc = CreateService();
        var (invokeToken, _) = svc.IssueNodeInvokeToken("b2-coder");

        Assert.False(svc.ValidateNodeHeartbeatToken(invokeToken, "b2-coder"));
        Assert.False(svc.ValidateNodeHeartbeatToken(invokeToken, "router"));
    }

    [Fact]
    public void InvokeToken_VerifiablePurelyFromJwks_AndScopedToSingleTargetNode()
    {
        using var svc = CreateService(invokeLifetimeSeconds: 60);
        var (invokeToken, _) = svc.IssueNodeInvokeToken("b2-coder");
        var (heartbeatToken, _) = svc.IssueNodeHeartbeatToken("b2-coder");

        // Parse JWKS like an external node wrapper would (no private key access)
        using var jwksDoc = JsonDocument.Parse(svc.GetJwksJson());
        var keys = jwksDoc.RootElement.GetProperty("keys");
        Assert.Equal(1, keys.GetArrayLength());

        var jwk = keys[0];
        Assert.Equal("EC", jwk.GetProperty("kty").GetString());
        Assert.Equal("P-256", jwk.GetProperty("crv").GetString());
        Assert.Equal("ES256", jwk.GetProperty("alg").GetString());
        Assert.Equal(svc.KeyId, jwk.GetProperty("kid").GetString());

        using var publicEcdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Base64UrlDecode(jwk.GetProperty("x").GetString()!),
                Y = Base64UrlDecode(jwk.GetProperty("y").GetString()!)
            }
        });

        Assert.True(VerifyInvokeToken(publicEcdsa, invokeToken, expectedAud: "b2-coder"));
        Assert.False(VerifyInvokeToken(publicEcdsa, invokeToken, expectedAud: "b2-neighbor"));
        Assert.False(VerifyInvokeToken(publicEcdsa, heartbeatToken, expectedAud: "b2-coder"));
    }

    [Fact]
    public void PersistedPrivateKey_ReloadsIdenticalKeyAcrossInstances()
    {
        var keyPath = Path.Combine(Path.GetTempPath(), $"router-key-{Guid.NewGuid():N}.pem");
        try
        {
            string token;
            string kid1;
            using (var svc1 = CreateService(privateKeyPath: keyPath))
            {
                kid1 = svc1.KeyId;
                (token, _) = svc1.IssueNodeHeartbeatToken("b2-restart");
            }

            using var svc2 = CreateService(privateKeyPath: keyPath);
            Assert.Equal(kid1, svc2.KeyId);
            Assert.True(svc2.ValidateNodeHeartbeatToken(token, "b2-restart"));
        }
        finally
        {
            if (File.Exists(keyPath)) File.Delete(keyPath);
        }
    }

    private static bool VerifyInvokeToken(ECDsa publicKey, string jwt, string expectedAud)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) return false;

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var sig = Base64UrlDecode(parts[2]);
        if (!publicKey.VerifyData(signingInput, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            return false;

        using var payloadDoc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
        var p = payloadDoc.RootElement;
        return p.GetProperty("iss").GetString() == "uniskv2-router"
            && p.GetProperty("sub").GetString() == "router"
            && p.GetProperty("aud").GetString() == expectedAud
            && p.GetProperty("scope").GetString() == RouterTokenService.InvokeScope
            && p.GetProperty("exp").GetInt64() > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }
}
