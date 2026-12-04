using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NodeWrapper.Tests;

internal sealed class TestEs256Key : IDisposable
{
    public ECDsa Key { get; }
    public string Kid { get; }
    public string JwksJson { get; }

    public TestEs256Key(string? kid = null)
    {
        Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = Key.ExportParameters(includePrivateParameters: false);
        var x = Base64UrlEncode(Pad32(pub.Q.X!));
        var y = Base64UrlEncode(Pad32(pub.Q.Y!));
        Kid = kid ?? $"kid-{Guid.NewGuid():N}"[..16];

        JwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new { kty = "EC", crv = "P-256", use = "sig", alg = "ES256", kid = Kid, x, y }
            }
        });
    }

    public string SignJwt(
        string aud,
        string scope = "a2a:invoke",
        string iss = "uniskv2-router",
        string sub = "router",
        int expiresInSeconds = 60,
        string? kidOverride = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            alg = "ES256",
            typ = "JWT",
            kid = kidOverride ?? Kid
        }));
        var payload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss,
            sub,
            aud,
            scope,
            iat = now,
            exp = now + expiresInSeconds,
            jti = Guid.NewGuid().ToString("N")
        }));
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var sig = Key.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{payload}.{Base64UrlEncode(sig)}";
    }

    public void Dispose() => Key.Dispose();

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == 32) return value;
        if (value.Length > 32) return value[^32..];
        var padded = new byte[32];
        Buffer.BlockCopy(value, 0, padded, 32 - value.Length, value.Length);
        return padded;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

    public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler;
    }

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : this((req, _) => Task.FromResult(handler(req)))
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _handler(request, cancellationToken);

    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
