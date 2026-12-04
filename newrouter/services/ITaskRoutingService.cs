using newrouter.models;

namespace newrouter.services;

public interface ITaskRoutingService
{
    /// <summary>
    /// Records taskId -> node (and the caller that created it). Never overwrites an existing route:
    /// returns false when the task id already belongs to another node or another caller.
    /// </summary>
    bool RecordTaskRoute(string taskId, string nodeId, string? contextId = null, string? callerNodeId = null);
    string? ResolveNodeId(string taskId);
    TaskRouteEntry? GetRoute(string taskId);
    void RemoveRoutesForNode(string nodeId);
}
