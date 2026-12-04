using A2A;

namespace newrouter.models;

public sealed record RegisterNodeRequest(
    string? NodeId,
    string HostUrl,
    IReadOnlyList<string>? Capabilities,
    IReadOnlyList<string>? WorkspaceModes,
    AgentCard AgentCard,
    string? Secret = null
);

/// <param name="Secret">
/// The node's auth-node secret, only on a node's first registration. The node keeps it to log in
/// to the auth node and to re-register later (after a restart, a lost token or a router key change).
/// </param>
public sealed record RegisterNodeResponse(
    string NodeId,
    string Token,
    DateTimeOffset ExpiresAt,
    string? Secret = null
);

public sealed record HeartbeatRequest(
    string NodeId,
    NodeStatus? Status
);

public enum HeartbeatResult
{
    Ok,
    NotFound,
    /// <summary>A valid signature, but not the node's current token (renewed or replaced since).</summary>
    StaleToken
}

public sealed record HeartbeatResponse(
    bool Ok,
    DateTimeOffset LastSeen,
    string? Token = null,
    DateTimeOffset? ExpiresAt = null
);
