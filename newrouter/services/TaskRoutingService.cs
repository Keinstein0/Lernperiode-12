using newrouter.data;

namespace newrouter.services;

public sealed class TaskRoutingService : ITaskRoutingService
{
    private readonly RouterDb _db;

    public TaskRoutingService(RouterDb db)
    {
        _db = db;
    }

    public void RecordTaskRoute(string taskId, string nodeId, string? contextId = null, string? callerNodeId = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO task_routes (task_id, node_id, context_id, caller_node_id, created_at_ms)
            VALUES ($taskId, $nodeId, $contextId, $callerNodeId, $createdAtMs)
            ON CONFLICT(task_id) DO UPDATE SET
                node_id = excluded.node_id,
                context_id = excluded.context_id,
                caller_node_id = excluded.caller_node_id,
                created_at_ms = excluded.created_at_ms;
            """;

        cmd.Parameters.AddWithValue("$taskId", taskId);
        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.Parameters.AddWithValue("$contextId", (object?)contextId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$callerNodeId", (object?)callerNodeId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$createdAtMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        cmd.ExecuteNonQuery();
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
