using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NodeWrapper;

public sealed record TokenValidationResult(bool IsValid, string? FailureReason = null)
{
    public static TokenValidationResult Valid() => new(true);
    public static TokenValidationResult Invalid(string reason) => new(false, reason);
}

/// <summary>
/// Fetches and caches the Router's public JWKS (ES256 / P-256) and validates inbound
/// Router -&gt; Node A2A invoke JWTs locally with strict iss/sub/aud/scope/exp enforcement.
/// </summary>
public sealed class JwksVerifier : IDisposable
{
    public const string ExpectedInvokeScope = "a2a:invoke";

    private readonly HttpClient _http;
    private readonly string _jwksUrl;
    private readonly string _expectedIssuer;
    private readonly TimeSpan _refreshCooldown;

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _keysLock = new();
    private Dictionary<string, ECDsa> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRefreshUtc = DateTimeOffset.MinValue;

    // jti -> exp of every invoke token accepted and not yet expired: each token works once,
    // so one captured on the wire (plain HTTP) can't be replayed.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _seenJtis = new(StringComparer.Ordinal);
    private long _lastPruneUnix;

    public JwksVerifier(
        HttpClient http,
        string routerBaseUrl,
        string expectedIssuer = "uniskv2-router",
        TimeSpan? refreshCooldown = null)
    {
        _http = http;
        _jwksUrl = $"{routerBaseUrl.TrimEnd('/')}/.well-known/jwks.json";
        _expectedIssuer = expectedIssuer;
        _refreshCooldown = refreshCooldown ?? TimeSpan.FromSeconds(5);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);
        try
        {
            using var resp = await _http.GetAsync(_jwksUrl, ct);
            resp.EnsureSuccessStatusCode();

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var doc = JsonSerializer.Deserialize(bytes, WrapperJsonContext.Default.JwksDocument)
                ?? throw new InvalidOperationException("Empty JWKS document returned by router.");

            var parsed = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
            foreach (var key in doc.Keys)
            {
                if (!string.Equals(key.Kty, "EC", StringComparison.Ordinal) ||
                    !string.Equals(key.Crv, "P-256", StringComparison.Ordinal) ||
                    string.IsNullOrWhiteSpace(key.Kid))
                {
                    continue;
                }

                var ecdsa = ECDsa.Create(new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    Q = new ECPoint
                    {
                        X = Base64UrlDecode(key.X),
                        Y = Base64UrlDecode(key.Y)
                    }
                });
                parsed[key.Kid] = ecdsa;
            }

            if (parsed.Count == 0)
            {
                throw new InvalidOperationException("Router JWKS contained no usable EC P-256 signing keys.");
            }

            Dictionary<string, ECDsa> oldKeys;
            lock (_keysLock)
            {
                oldKeys = _keys;
                _keys = parsed;
                _lastRefreshUtc = DateTimeOffset.UtcNow;
            }

            foreach (var old in oldKeys.Values)
            {
                old.Dispose();
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<TokenValidationResult> ValidateInvokeTokenAsync(
        string? authorizationHeader,
        string expectedNodeId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader) ||
            !authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return TokenValidationResult.Invalid("Missing or malformed Bearer Authorization header.");
        }

        var jwt = authorizationHeader["Bearer ".Length..].Trim();
        var parts = jwt.Split('.');
        if (parts.Length != 3)
        {
            return TokenValidationResult.Invalid("Malformed JWT.");
        }

        byte[] headerBytes, payloadBytes, signatureBytes;
        try
        {
            headerBytes = Base64UrlDecode(parts[0]);
            payloadBytes = Base64UrlDecode(parts[1]);
            signatureBytes = Base64UrlDecode(parts[2]);
        }
        catch
        {
            return TokenValidationResult.Invalid("Invalid base64url encoding in JWT.");
        }

        string? kid;
        try
        {
            using var headerDoc = JsonDocument.Parse(headerBytes);
            var header = headerDoc.RootElement;
            if (!StringClaimEquals(header, "alg", "ES256"))
                return TokenValidationResult.Invalid("Unsupported JWT alg.");

            if (!header.TryGetProperty("kid", out var kidProp) || kidProp.ValueKind != JsonValueKind.String)
                return TokenValidationResult.Invalid("Missing JWT kid.");

            kid = kidProp.GetString();
            if (string.IsNullOrWhiteSpace(kid))
                return TokenValidationResult.Invalid("Empty JWT kid.");
        }
        catch
        {
            return TokenValidationResult.Invalid("Malformed JWT header JSON.");
        }

        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var verified = TryVerifyWithCachedKey(kid, signingInput, signatureBytes, out var keyFound);
        if (!keyFound && ShouldRefreshForUnknownKid())
        {
            try
            {
                await RefreshAsync(ct);
                verified = TryVerifyWithCachedKey(kid, signingInput, signatureBytes, out keyFound);
            }
            catch
            {
                return TokenValidationResult.Invalid("Failed to refresh router JWKS.");
            }
        }

        if (!keyFound)
            return TokenValidationResult.Invalid("Unknown JWT kid.");

        if (!verified)
            return TokenValidationResult.Invalid("Invalid JWT signature.");

        try
        {
            using var payloadDoc = JsonDocument.Parse(payloadBytes);
            var payload = payloadDoc.RootElement;

            if (!StringClaimEquals(payload, "iss", _expectedIssuer))
                return TokenValidationResult.Invalid("Unexpected JWT iss.");
            if (!StringClaimEquals(payload, "sub", "router"))
                return TokenValidationResult.Invalid("Unexpected JWT sub.");
            if (!StringClaimEquals(payload, "aud", expectedNodeId))
                return TokenValidationResult.Invalid("JWT aud does not match this node.");
            if (!StringClaimEquals(payload, "scope", ExpectedInvokeScope))
                return TokenValidationResult.Invalid("JWT scope is not a2a:invoke.");

            if (!payload.TryGetProperty("exp", out var expProp) || !expProp.TryGetInt64(out var expUnix))
                return TokenValidationResult.Invalid("Missing or invalid JWT exp.");

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (expUnix <= nowUnix)
                return TokenValidationResult.Invalid("JWT is expired.");

            if (!payload.TryGetProperty("jti", out var jtiProp) || jtiProp.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(jtiProp.GetString()))
                return TokenValidationResult.Invalid("Missing JWT jti.");

            PruneSeenJtis(nowUnix);
            if (!_seenJtis.TryAdd(jtiProp.GetString()!, expUnix))
                return TokenValidationResult.Invalid("JWT was already used (replay).");

            return TokenValidationResult.Valid();
        }
        catch
        {
            return TokenValidationResult.Invalid("Malformed JWT payload JSON.");
        }
    }

    public void Dispose()
    {
        lock (_keysLock)
        {
            foreach (var key in _keys.Values)
            {
                key.Dispose();
            }
            _keys.Clear();
        }
        _refreshLock.Dispose();
    }

    private void PruneSeenJtis(long nowUnix)
    {
        if (nowUnix - Interlocked.Read(ref _lastPruneUnix) < 30) return;
        Interlocked.Exchange(ref _lastPruneUnix, nowUnix);
        foreach (var (jti, exp) in _seenJtis)
        {
            if (exp <= nowUnix) _seenJtis.TryRemove(jti, out _);
        }
    }

    private bool ShouldRefreshForUnknownKid()
    {
        lock (_keysLock)
        {
            return _keys.Count == 0 || (DateTimeOffset.UtcNow - _lastRefreshUtc) >= _refreshCooldown;
        }
    }

    private bool TryVerifyWithCachedKey(string kid, byte[] signingInput, byte[] signature, out bool keyFound)
    {
        lock (_keysLock)
        {
            if (!_keys.TryGetValue(kid, out var ecdsa))
            {
                keyFound = false;
                return false;
            }

            keyFound = true;
            return ecdsa.VerifyData(
                signingInput,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
    }

    private static bool StringClaimEquals(JsonElement element, string propertyName, string expected) =>
        element.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        string.Equals(prop.GetString(), expected, StringComparison.Ordinal);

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
