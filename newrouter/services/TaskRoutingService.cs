using newrouter.data;
using newrouter.models;

namespace newrouter.services;

public sealed class TaskRoutingService : ITaskRoutingService
{
    private readonly RouterDb _db;

    public TaskRoutingService(RouterDb db)
    {
        _db = db;
    }

    public bool RecordTaskRoute(string taskId, string nodeId, string? contextId = null, string? callerNodeId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        // A route is never overwritten: a node (or a caller choosing message.taskId) must not be able
        // to move someone else's task to another node.
        cmd.CommandText = """
            INSERT INTO task_routes (task_id, node_id, context_id, caller_node_id, created_at_ms)
            VALUES ($taskId, $nodeId, $contextId, $callerNodeId, $createdAtMs)
            ON CONFLICT(task_id) DO NOTHING;
            """;

        cmd.Parameters.AddWithValue("$taskId", taskId);
        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.Parameters.AddWithValue("$contextId", (object?)contextId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$callerNodeId", (object?)callerNodeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$createdAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        cmd.ExecuteNonQuery();

        var existing = GetRoute(taskId);
        return existing is not null &&
               string.Equals(existing.NodeId, nodeId, StringComparison.Ordinal) &&
               string.Equals(existing.CallerNodeId, callerNodeId, StringComparison.Ordinal);
    }

    public TaskRouteEntry? GetRoute(string taskId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT task_id, node_id, context_id, caller_node_id, created_at_ms FROM task_routes WHERE task_id = $taskId;";
        cmd.Parameters.AddWithValue("$taskId", taskId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new TaskRouteEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4)));
    }

    public string? ResolveNodeId(string taskId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT node_id FROM task_routes WHERE task_id = $taskId;";
        cmd.Parameters.AddWithValue("$taskId", taskId);
        return cmd.ExecuteScalar() as string;
    }

    public void RemoveRoutesForNode(string nodeId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM task_routes WHERE node_id = $nodeId;";
        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.ExecuteNonQuery();
    }
}
