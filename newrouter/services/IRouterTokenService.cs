namespace newrouter.services;

public interface IRouterTokenService
{
    string KeyId { get; }
    string Issuer { get; }
    string GetJwksJson();
    (string Token, DateTimeOffset ExpiresAt) IssueNodeHeartbeatToken(string nodeId);
    /// <summary>Like <see cref="IssueNodeHeartbeatToken"/>, plus the token's jti (stored per node, see R4 in STACK.md).</summary>
    (string Token, DateTimeOffset ExpiresAt, string Jti) IssueNodeHeartbeatTokenWithId(string nodeId);
    bool ValidateNodeHeartbeatToken(string token, string expectedNodeId);
    bool ValidateNodeHeartbeatToken(string token, string expectedNodeId, out string? jti);
    (string Token, DateTimeOffset ExpiresAt) IssueNodeInvokeToken(string targetNodeId);
}
