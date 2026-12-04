using newrouter.models;

namespace newrouter.services;

public interface INodeRegistryService
{
    NodeModel UpsertNode(NodeModel node);
    NodeModel? UpdateHeartbeat(string nodeId, NodeStatus? status);

    /// <summary>Makes <paramref name="jti"/> the node's only valid heartbeat token.</summary>
    void SetTokenJti(string nodeId, string jti);

    /// <summary>
    /// Heartbeat with token rotation: succeeds only if <paramref name="presentedJti"/> is the node's
    /// current token (or the node has none recorded yet), then makes <paramref name="newJti"/> current.
    /// </summary>
    HeartbeatResult RotateHeartbeat(string nodeId, NodeStatus? status, string presentedJti, string newJti, out NodeModel? node);
    NodeModel? GetNode(string nodeId);

    /// <summary>The node, if it is registered, not Offline and heartbeated within the timeout; else null.</summary>
    NodeModel? GetLiveNode(string nodeId);
    IReadOnlyList<NodeModel> GetActiveNodes();
    bool EvictNode(string nodeId);
}
