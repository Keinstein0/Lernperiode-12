using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace newrouter.services;

/// <summary>
/// Issues and validates asymmetric ES256 (ECDSA P-256) JWTs for Router &lt;-&gt; Node communication
/// and publishes the Router's public key as RFC 7517 JWKS.
/// </summary>
public sealed class RouterTokenService : IRouterTokenService, IDisposable
{
    public const string HeartbeatScope = "node:heartbeat";
    public const string InvokeScope = "a2a:invoke";

    private readonly object _keyLock = new();
    private readonly ECDsa _ecdsa;
    private readonly TimeSpan _heartbeatLifetime;
    private readonly TimeSpan _invokeLifetime;
    private readonly string _jwksJson;

    public string KeyId { get; }
    public string Issuer { get; }

    public RouterTokenService(IConfiguration configuration)
    {
        Issuer = configuration["RouterAuth:Issuer"] ?? "uniskv2-router";

        var hbSeconds = configuration.GetValue<int?>("RouterAuth:TokenLifetimeSeconds");
        if (hbSeconds.HasValue)
        {
            _heartbeatLifetime = TimeSpan.FromSeconds(hbSeconds.Value);
        }
        else
        {
            var hbMinutes = configuration.GetValue<int?>("RouterAuth:TokenLifetimeMinutes") ?? 60;
            _heartbeatLifetime = TimeSpan.FromMinutes(hbMinutes);
        }

        var invokeSeconds = configuration.GetValue<int?>("RouterAuth:InvokeTokenLifetimeSeconds") ?? 60;
        _invokeLifetime = TimeSpan.FromSeconds(invokeSeconds);

        _ecdsa = LoadOrCreateKey(configuration);

        var pub = _ecdsa.ExportParameters(includePrivateParameters: false);
        var x = Base64UrlEncode(PadCoordinate(pub.Q.X!, 32));
        var y = Base64UrlEncode(PadCoordinate(pub.Q.Y!, 32));

        // RFC 7638 canonical JWK thumbprint for EC keys (lexicographical keys: crv, kty, x, y)
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{x}\",\"y\":\"{y}\"}}";
        var thumbprint = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        KeyId = Base64UrlEncode(thumbprint[..16]);

        _jwksJson = JsonSerializer.Serialize(new
        {
            keys = new[]
            {
                new
                {
                    kty = "EC",
                    crv = "P-256",
                    use = "sig",
                    alg = "ES256",
                    kid = KeyId,
                    x,
                    y
                }
            }
        });
    }

    public string GetJwksJson() => _jwksJson;

    public (string Token, DateTimeOffset ExpiresAt) IssueNodeHeartbeatToken(string nodeId)
    {
        var (token, expiresAt, _) = IssueNodeHeartbeatTokenWithId(nodeId);
        return (token, expiresAt);
    }

    public (string Token, DateTimeOffset ExpiresAt, string Jti) IssueNodeHeartbeatTokenWithId(string nodeId)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(_heartbeatLifetime);
        var jti = Guid.NewGuid().ToString("N");
        var token = SignJwt(new
        {
            iss = Issuer,
            sub = nodeId,
            aud = Issuer,
            scope = HeartbeatScope,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds(),
            jti
        });
        return (token, expiresAt, jti);
    }

    public (string Token, DateTimeOffset ExpiresAt) IssueNodeInvokeToken(string targetNodeId)
    {
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(_invokeLifetime);
        var token = SignJwt(new
        {
            iss = Issuer,
            sub = "router",
            aud = targetNodeId,
            scope = InvokeScope,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds(),
            jti = Guid.NewGuid().ToString("N")
        });
        return (token, expiresAt);
    }

    public bool ValidateNodeHeartbeatToken(string token, string expectedNodeId) =>
        ValidateNodeHeartbeatToken(token, expectedNodeId, out _);

    public bool ValidateNodeHeartbeatToken(string token, string expectedNodeId, out string? jti)
    {
        jti = null;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(expectedNodeId))
        {
            return false;
        }

        try
        {
            var parts = token.Split('.');
            if (parts.Length != 3)
            {
                return false;
            }

            var headerBytes = Base64UrlDecode(parts[0]);
            var payloadBytes = Base64UrlDecode(parts[1]);
            var signatureBytes = Base64UrlDecode(parts[2]);

            using var headerDoc = JsonDocument.Parse(headerBytes);
            var header = headerDoc.RootElement;
            if (!StringClaimEquals(header, "alg", "ES256") ||
                !StringClaimEquals(header, "kid", KeyId))
            {
                return false;
            }

            var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            bool signatureValid;
            lock (_keyLock)
            {
                signatureValid = _ecdsa.VerifyData(
                    signingInput,
                    signatureBytes,
                    HashAlgorithmName.SHA256,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }

            if (!signatureValid)
            {
                return false;
            }

            using var payloadDoc = JsonDocument.Parse(payloadBytes);
            var payload = payloadDoc.RootElement;

            if (!StringClaimEquals(payload, "iss", Issuer) ||
                !StringClaimEquals(payload, "aud", Issuer) ||
                !StringClaimEquals(payload, "sub", expectedNodeId) ||
                !StringClaimEquals(payload, "scope", HeartbeatScope))
            {
                return false;
            }

            if (!payload.TryGetProperty("exp", out var expProp) || !expProp.TryGetInt64(out var expUnix))
            {
                return false;
            }

            if (expUnix <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                return false;
            }

            jti = payload.TryGetProperty("jti", out var jtiProp) && jtiProp.ValueKind == JsonValueKind.String
                ? jtiProp.GetString()
                : null;
            return !string.IsNullOrEmpty(jti);
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _ecdsa.Dispose();
    }

    private string SignJwt(object payload)
    {
        var headerJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            alg = "ES256",
            typ = "JWT",
            kid = KeyId
        });
        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(payload);

        var headerSegment = Base64UrlEncode(headerJson);
        var payloadSegment = Base64UrlEncode(payloadJson);
        var signingInput = Encoding.ASCII.GetBytes($"{headerSegment}.{payloadSegment}");

        byte[] signature;
        lock (_keyLock)
        {
            signature = _ecdsa.SignData(
                signingInput,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }

        return $"{headerSegment}.{payloadSegment}.{Base64UrlEncode(signature)}";
    }

    private static ECDsa LoadOrCreateKey(IConfiguration configuration)
    {
        var inlinePem = configuration["RouterAuth:PrivateKeyPem"];
        if (!string.IsNullOrWhiteSpace(inlinePem))
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(inlinePem);
            return ecdsa;
        }

        var keyPath = configuration["RouterAuth:PrivateKeyPath"];
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            var dbPath = configuration["Database:Path"];
            if (!string.IsNullOrWhiteSpace(dbPath) &&
                !dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            {
                keyPath = dbPath + ".signing.pem";
            }
        }

        if (string.IsNullOrWhiteSpace(keyPath))
        {
            return ECDsa.Create(ECCurve.NamedCurves.nistP256);
        }

        if (File.Exists(keyPath))
        {
            var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(File.ReadAllText(keyPath));
            return ecdsa;
        }

        var generated = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var dir = Path.GetDirectoryName(keyPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var pem = generated.ExportECPrivateKeyPem();
        File.WriteAllText(keyPath, pem);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Best-effort permission tightening on non-POSIX mounts
            }
        }

        return generated;
    }

    private static bool StringClaimEquals(JsonElement element, string propertyName, string expected) =>
        element.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        string.Equals(prop.GetString(), expected, StringComparison.Ordinal);

    private static byte[] PadCoordinate(byte[] value, int size)
    {
        if (value.Length == size) return value;
        if (value.Length > size) return value[^size..];

        var padded = new byte[size];
        Buffer.BlockCopy(value, 0, padded, size - value.Length, value.Length);
        return padded;
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[] Base64UrlDecode(string input)
    {
        var padded = input.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            case 0: break;
            default: throw new FormatException("Invalid base64url string.");
        }

        return Convert.FromBase64String(padded);
    }
}
