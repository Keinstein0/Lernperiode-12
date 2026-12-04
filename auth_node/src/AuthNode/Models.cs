using System.Text.Json.Serialization;

namespace AuthNode;

// The JSON contract is the router's (newrouter/models/NodePermissionModel.cs and
// newrouter/services/AuthService.cs): camelCase keys, the router's field names.
// Incoming keys are matched case-insensitively.

// ── Requests ────────────────────────────────────────────────────────────────

/// <summary>POST /auth/node/login, JSON variant (router's AuthLoginRequest).</summary>
public sealed record LoginRequest(string? NodeId, string? Secret);

/// <summary>POST /auth/permissions/check (router's PermissionCheckRequest).</summary>
public sealed record CheckRequest(string? CallerToken, string? TargetNodeId, string? Action);

/// <summary>POST /auth/permissions/filter (router's PermissionFilterRequest).</summary>
public sealed record FilterRequest(string? CallerToken, List<string>? NodeIds, string? Action);

/// <summary>POST /auth/nodes (router's RegisterAuthNodeRequest; name/host optional extras).</summary>
public sealed record RegisterRequest(string? NodeId, string? Name = null, string? Host = null);

/// <summary>PATCH /auth/nodes/{nodeId} (router's UpdatePermissionsRequest).</summary>
public sealed record UpdatePermissionsRequest(List<string>? AddAllowedNodes, List<string>? RemoveAllowedNodes);

// ── Responses ───────────────────────────────────────────────────────────────

/// <summary>JSON login answer (router's AuthLoginResponse, plus type and lifetime).</summary>
public sealed record LoginResponse(string Token, string TokenType, DateTimeOffset ExpiresAt, int ExpiresIn, string NodeId);

/// <summary>Form login answer: OAuth 2.1 token response (RFC 6749 §5.1), so snake_case by spec.</summary>
public sealed record OAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("token_type")] string TokenType,
    [property: JsonPropertyName("expires_in")] int ExpiresIn);

/// <summary>OAuth error (RFC 6749 §5.2), only used by the form login.</summary>
public sealed record OAuthError(
    [property: JsonPropertyName("error")] string Error,
    [property: JsonPropertyName("error_description")] string ErrorDescription);

/// <summary>Router's PermissionCheckResponse. CallerNodeId is null when the caller token is invalid.</summary>
public sealed record CheckResponse(bool Allowed, string Reason, string? CallerNodeId);

/// <summary>Router's PermissionFilterResponse.</summary>
public sealed record FilterResponse(List<string> AllowedNodeIds, string? CallerNodeId);

/// <summary>Router's RegisterAuthNodeResponse. The secret is returned once and never again.</summary>
public sealed record RegisterResponse(string NodeId, string OneTimeSecret);

/// <summary>Router's NodePermissionModel (plus name/host/createdAt).</summary>
public sealed record NodeView(string NodeId, string? Name, string? Host, bool IsAdmin,
    List<string> AllowedTargetNodes, DateTimeOffset CreatedAt);

public sealed record ErrorResponse(string Error, string ErrorDescription);

// ── Source-generated JSON (no reflection) ───────────────────────────────────

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(CheckRequest))]
[JsonSerializable(typeof(FilterRequest))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(UpdatePermissionsRequest))]
[JsonSerializable(typeof(LoginResponse))]
[JsonSerializable(typeof(OAuthTokenResponse))]
[JsonSerializable(typeof(OAuthError))]
[JsonSerializable(typeof(CheckResponse))]
[JsonSerializable(typeof(FilterResponse))]
[JsonSerializable(typeof(RegisterResponse))]
[JsonSerializable(typeof(NodeView))]
[JsonSerializable(typeof(List<NodeView>))]
[JsonSerializable(typeof(ErrorResponse))]
internal sealed partial class AuthJsonContext : JsonSerializerContext;
