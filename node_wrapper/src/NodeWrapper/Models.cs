using System.Text.Json;
using System.Text.Json.Serialization;

namespace NodeWrapper;

public sealed record JwksDocument(JwkKey[] Keys);

public sealed record JwkKey(
    string Kty,
    string Crv,
    string? Use,
    string? Alg,
    string Kid,
    string X,
    string Y);

public sealed record RegisterNodeRequest(
    string? NodeId,
    string HostUrl,
    string[] Capabilities,
    string[] WorkspaceModes,
    JsonElement AgentCard,
    string? Secret = null);

/// <param name="Secret">The node's secret; the router hands it out only at the first registration.</param>
public sealed record RegisterNodeResponse(
    string NodeId,
    string Token,
    DateTimeOffset ExpiresAt,
    string? Secret = null);

/// <summary>What the wrapper keeps across restarts (STATE_FILE).</summary>
public sealed record WrapperState(
    string RouterUrl,
    string NodeId,
    string? Token,
    DateTimeOffset? ExpiresAt,
    string? Secret);

public sealed record HeartbeatRequest(
    string NodeId,
    int? Status);

public sealed record HeartbeatResponse(
    bool Ok,
    DateTimeOffset LastSeen,
    string? Token = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record HealthResponse(
    string Status,
    bool Ready,
    string? NodeId,
    int InFlightRequests);

public sealed record ErrorResponse(string Error);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(JwksDocument))]
[JsonSerializable(typeof(JwkKey))]
[JsonSerializable(typeof(RegisterNodeRequest))]
[JsonSerializable(typeof(RegisterNodeResponse))]
[JsonSerializable(typeof(HeartbeatRequest))]
[JsonSerializable(typeof(HeartbeatResponse))]
[JsonSerializable(typeof(HealthResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(WrapperState))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
internal sealed partial class WrapperJsonContext : JsonSerializerContext;
