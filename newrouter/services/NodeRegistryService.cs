using System.Text.Json;
using A2A;
using Microsoft.Data.Sqlite;
using newrouter.data;
using newrouter.models;

namespace newrouter.services;

public sealed class NodeRegistryService : INodeRegistryService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly RouterDb _db;
    private readonly TimeSpan _heartbeatTimeout;

    public NodeRegistryService(RouterDb db, IConfiguration configuration)
    {
        _db = db;
        var timeoutSeconds = configuration.GetValue<int?>("Registry:HeartbeatTimeoutSeconds") ?? 90;
        _heartbeatTimeout = TimeSpan.FromSeconds(timeoutSeconds);
    }

    public NodeModel UpsertNode(NodeModel node)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO nodes (
                node_id, host_url, capabilities_json, workspace_modes_json,
                agent_card_json, status, last_seen_ms, embedding
            )
            VALUES (
                $nodeId, $hostUrl, $capabilities, $workspaceModes,
                $agentCard, $status, $lastSeenMs, $embedding
            )
            ON CONFLICT(node_id) DO UPDATE SET
                host_url = excluded.host_url,
                capabilities_json = excluded.capabilities_json,
                workspace_modes_json = excluded.workspace_modes_json,
                agent_card_json = excluded.agent_card_json,
                status = excluded.status,
                last_seen_ms = excluded.last_seen_ms,
                embedding = excluded.embedding;
            """;

        cmd.Parameters.AddWithValue("$nodeId", node.NodeId);
        cmd.Parameters.AddWithValue("$hostUrl", node.HostUrl);
        cmd.Parameters.AddWithValue("$capabilities", JsonSerializer.Serialize(node.Capabilities, JsonOptions));
        cmd.Parameters.AddWithValue("$workspaceModes", JsonSerializer.Serialize(node.WorkspaceModes, JsonOptions));
        cmd.Parameters.AddWithValue("$agentCard", JsonSerializer.Serialize(node.AgentCard, JsonOptions));
        cmd.Parameters.AddWithValue("$status", (int)node.Status);
        cmd.Parameters.AddWithValue("$lastSeenMs", node.LastSeen.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$embedding", SerializeEmbedding(node.Embedding));

        cmd.ExecuteNonQuery();
        return node;
    }

    public NodeModel? UpdateHeartbeat(string nodeId, NodeStatus? status)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE nodes
            SET status = COALESCE($status, status),
                last_seen_ms = $lastSeenMs
            WHERE node_id = $nodeId
            RETURNING node_id, host_url, capabilities_json, workspace_modes_json,
                      agent_card_json, status, last_seen_ms, embedding;
            """;

        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.Parameters.AddWithValue("$status", status.HasValue ? (int)status.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSeenMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    public void SetTokenJti(string nodeId, string jti)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE nodes SET token_jti = $jti WHERE node_id = $nodeId;";
        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.Parameters.AddWithValue("$jti", jti);
        cmd.ExecuteNonQuery();
    }

    public HeartbeatResult RotateHeartbeat(string nodeId, NodeStatus? status, string presentedJti, string newJti, out NodeModel? node)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        // One statement, so two heartbeats with the same token can't both win.
        cmd.CommandText = """
            UPDATE nodes
            SET status = COALESCE($status, status),
                last_seen_ms = $lastSeenMs,
                token_jti = $newJti
            WHERE node_id = $nodeId
              AND (token_jti IS NULL OR token_jti = $presentedJti)
            RETURNING node_id, host_url, capabilities_json, workspace_modes_json,
                      agent_card_json, status, last_seen_ms, embedding;
            """;

        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        cmd.Parameters.AddWithValue("$status", status.HasValue ? (int)status.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$lastSeenMs", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("$presentedJti", presentedJti);
        cmd.Parameters.AddWithValue("$newJti", newJti);

        using (var reader = cmd.ExecuteReader())
        {
            if (reader.Read())
            {
                node = ReadNode(reader);
                return HeartbeatResult.Ok;
            }
        }

        node = null;
        return GetNode(nodeId) is null ? HeartbeatResult.NotFound : HeartbeatResult.StaleToken;
    }

    public NodeModel? GetNode(string nodeId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT node_id, host_url, capabilities_json, workspace_modes_json,
                   agent_card_json, status, last_seen_ms, embedding
            FROM nodes
            WHERE node_id = $nodeId;
            """;

        cmd.Parameters.AddWithValue("$nodeId", nodeId);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadNode(reader) : null;
    }

    public NodeModel? GetLiveNode(string nodeId)
    {
        var node = GetNode(nodeId);
        return node is not null &&
               node.Status != NodeStatus.Offline &&
               node.LastSeen >= DateTimeOffset.UtcNow - _heartbeatTimeout
            ? node
            : null;
    }

    public IReadOnlyList<NodeModel> GetActiveNodes()
    {
        var cutoffMs = (DateTimeOffset.UtcNow - _heartbeatTimeout).ToUnixTimeMilliseconds();

        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT node_id, host_url, capabilities_json, workspace_modes_json,
                   agent_card_json, status, last_seen_ms, embedding
            FROM nodes
            WHERE status != $offline AND last_seen_ms >= $cutoffMs;
            """;

        cmd.Parameters.AddWithValue("$offline", (int)NodeStatus.Offline);
        cmd.Parameters.AddWithValue("$cutoffMs", cutoffMs);

        var results = new List<NodeModel>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadNode(reader));
        }

        return results;
    }

    public bool EvictNode(string nodeId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM nodes WHERE node_id = $nodeId;";
        cmd.Parameters.AddWithValue("$nodeId", nodeId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static NodeModel ReadNode(SqliteDataReader reader)
    {
        var capabilities = JsonSerializer.Deserialize<string[]>(reader.GetString(2), JsonOptions) ?? [];
        var workspaceModes = JsonSerializer.Deserialize<string[]>(reader.GetString(3), JsonOptions) ?? [];
        var agentCard = JsonSerializer.Deserialize<AgentCard>(reader.GetString(4), JsonOptions)
            ?? throw new InvalidOperationException($"Failed to deserialize AgentCard for node '{reader.GetString(0)}'.");
        var embeddingBytes = reader.IsDBNull(7) ? [] : reader.GetFieldValue<byte[]>(7);

        return new NodeModel
        {
            NodeId = reader.GetString(0),
            HostUrl = reader.GetString(1),
            Capabilities = capabilities,
            WorkspaceModes = workspaceModes,
            AgentCard = agentCard,
            Status = (NodeStatus)reader.GetInt32(5),
            LastSeen = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
            Embedding = DeserializeEmbedding(embeddingBytes)
        };
    }

    private static byte[] SerializeEmbedding(float[] embedding)
    {
        if (embedding.Length == 0)
        {
            return [];
        }

        var bytes = new byte[embedding.Length * sizeof(float)];
        Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] DeserializeEmbedding(byte[] bytes)
    {
        if (bytes.Length == 0)
        {
            return [];
        }

        var floats = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, floats, 0, floats.Length * sizeof(float));
        return floats;
    }
}
