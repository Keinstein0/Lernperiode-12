namespace newrouter.services;

public interface IRouterTokenService
{
    string KeyId { get; }
    string Issuer { get; }
    string GetJwksJson();
    (string Token, DateTimeOffset ExpiresAt) IssueNodeHeartbeatToken(string nodeId);
    bool ValidateNodeHeartbeatToken(string token, string expectedNodeId);
    (string Token, DateTimeOffset ExpiresAt) IssueNodeInvokeToken(string targetNodeId);
}
