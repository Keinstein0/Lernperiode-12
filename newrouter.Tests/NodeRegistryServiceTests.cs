using A2A;
using newrouter.data;
using newrouter.models;
using newrouter.services;

namespace newrouter.Tests;

public class NodeRegistryServiceTests : IDisposable
{
    private readonly TestDbHelper _testDb = new();

    private NodeRegistryService CreateRegistry(int timeoutSeconds = 90) =>
        new(_testDb.Db, _testDb.CreateConfiguration(timeoutSeconds));

    public void Dispose() => _testDb.Dispose();

    private static NodeModel MakeNode(string id, NodeStatus status = NodeStatus.Free, DateTimeOffset? lastSeen = null) =>
        new()
        {
            NodeId = id,
            HostUrl = $"http://{id}:8080",
            AgentCard = new AgentCard { Name = id, Description = "test" },
            Status = status,
            LastSeen = lastSeen ?? DateTimeOffset.UtcNow
        };

    [Fact]
    public void UpsertAndGet_StoresAndRetrievesNode()
    {
        var reg = CreateRegistry();
        var node = MakeNode("b2-1");
        reg.UpsertNode(node);

        var fetched = reg.GetNode("b2-1");
        Assert.NotNull(fetched);
        Assert.Equal("b2-1", fetched.NodeId);
    }

    [Fact]
    public void UpdateHeartbeat_UnknownNode_ReturnsNull()
    {
        var reg = CreateRegistry();
        Assert.Null(reg.UpdateHeartbeat("missing", NodeStatus.Free));
    }

    [Fact]
    public void UpdateHeartbeat_UpdatesStatusAndLastSeen()
    {
        var reg = CreateRegistry();
        var oldTime = DateTimeOffset.UtcNow.AddMinutes(-1);
        reg.UpsertNode(MakeNode("b2-1", NodeStatus.Free, oldTime));

        var updated = reg.UpdateHeartbeat("b2-1", NodeStatus.Busy);
        Assert.NotNull(updated);
        Assert.Equal(NodeStatus.Busy, updated.Status);
        Assert.True(updated.LastSeen > oldTime);
    }

    [Fact]
    public void GetActiveNodes_ExcludesOfflineAndExpiredNodes()
    {
        var reg = CreateRegistry(timeoutSeconds: 30);
        reg.UpsertNode(MakeNode("active", NodeStatus.Free, DateTimeOffset.UtcNow));
        reg.UpsertNode(MakeNode("offline", NodeStatus.Offline, DateTimeOffset.UtcNow));
        reg.UpsertNode(MakeNode("expired", NodeStatus.Free, DateTimeOffset.UtcNow.AddSeconds(-60)));

        var active = reg.GetActiveNodes();
        Assert.Single(active);
        Assert.Equal("active", active[0].NodeId);
    }

    [Fact]
    public void EvictNode_RemovesNode()
    {
        var reg = CreateRegistry();
        reg.UpsertNode(MakeNode("b2-1"));

        Assert.True(reg.EvictNode("b2-1"));
        Assert.Null(reg.GetNode("b2-1"));
        Assert.False(reg.EvictNode("b2-1"));
    }

    [Fact]
    public void UpdateHeartbeat_NullStatus_PreservesExistingStatus()
    {
        var reg = CreateRegistry();
        reg.UpsertNode(MakeNode("b2-1", NodeStatus.Busy, DateTimeOffset.UtcNow.AddMinutes(-1)));

        var updated = reg.UpdateHeartbeat("b2-1", status: null);
        Assert.NotNull(updated);
        Assert.Equal(NodeStatus.Busy, updated.Status);
    }

    [Fact]
    public void UpsertNode_ExistingNode_OverwritesFields()
    {
        var reg = CreateRegistry();
        reg.UpsertNode(MakeNode("b2-1", NodeStatus.Free));

        var replacement = new NodeModel
        {
            NodeId = "b2-1",
            HostUrl = "http://b2-1-v2:9090",
            Capabilities = ["git", "docker"],
            WorkspaceModes = ["conngit"],
            AgentCard = new AgentCard { Name = "Updated", Description = "v2" },
            Status = NodeStatus.Busy,
            Embedding = [0.5f, -0.5f]
        };

        reg.UpsertNode(replacement);

        var fetched = reg.GetNode("b2-1");
        Assert.NotNull(fetched);
        Assert.Equal("http://b2-1-v2:9090", fetched.HostUrl);
        Assert.Equal(["git", "docker"], fetched.Capabilities);
        Assert.Equal(["conngit"], fetched.WorkspaceModes);
        Assert.Equal(NodeStatus.Busy, fetched.Status);
        Assert.Equal([0.5f, -0.5f], fetched.Embedding);
    }

    [Fact]
    public void DataPersistsAcrossNewServiceInstance()
    {
        var savedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var original = new NodeModel
        {
            NodeId = "b2-persist",
            HostUrl = "http://b2-persist:8080",
            Capabilities = ["git", "python"],
            WorkspaceModes = ["git", "files"],
            AgentCard = new AgentCard
            {
                Name = "Persist Worker",
                Description = "Survives restart",
                Skills = [new AgentSkill { Id = "s1", Name = "Code", Description = "Writes code" }]
            },
            Status = NodeStatus.Busy,
            LastSeen = savedAt,
            Embedding = [0.25f, -0.5f, 0.75f, 1.0f]
        };

        var reg1 = CreateRegistry();
        reg1.UpsertNode(original);

        // Simulate router restart by opening a fresh RouterDb and NodeRegistryService on the same file
        var reopenedDb = new RouterDb(_testDb.DbPath);
        var reg2 = new NodeRegistryService(reopenedDb, _testDb.CreateConfiguration());

        var fetched = reg2.GetNode("b2-persist");
        Assert.NotNull(fetched);
        Assert.Equal(original.NodeId, fetched.NodeId);
        Assert.Equal(original.HostUrl, fetched.HostUrl);
        Assert.Equal(original.Capabilities, fetched.Capabilities);
        Assert.Equal(original.WorkspaceModes, fetched.WorkspaceModes);
        Assert.Equal(original.AgentCard.Name, fetched.AgentCard.Name);
        Assert.Equal(original.AgentCard.Description, fetched.AgentCard.Description);
        Assert.Single(fetched.AgentCard.Skills);
        Assert.Equal("Code", fetched.AgentCard.Skills[0].Name);
        Assert.Equal(original.Status, fetched.Status);
        Assert.Equal(original.LastSeen, fetched.LastSeen);
        Assert.Equal(original.Embedding, fetched.Embedding);
    }

    [Fact]
    public void RotateHeartbeat_OnlyTheCurrentTokenWorks_AndEachUseReplacesIt()
    {
        var reg = CreateRegistry();
        reg.UpsertNode(MakeNode("b2-1"));
        reg.SetTokenJti("b2-1", "jti-1");

        Assert.Equal(HeartbeatResult.Ok, reg.RotateHeartbeat("b2-1", NodeStatus.Busy, "jti-1", "jti-2", out var node));
        Assert.Equal(NodeStatus.Busy, node!.Status);
        Assert.Equal(HeartbeatResult.StaleToken, reg.RotateHeartbeat("b2-1", null, "jti-1", "jti-3", out _));   // replayed
        Assert.Equal(HeartbeatResult.Ok, reg.RotateHeartbeat("b2-1", null, "jti-2", "jti-3", out _));
        Assert.Equal(HeartbeatResult.NotFound, reg.RotateHeartbeat("missing", null, "x", "y", out _));
    }

    [Fact]
    public void RotateHeartbeat_NodeWithoutARecordedToken_AcceptsAnyValidOneOnce()
    {
        // rows written before token rotation existed have token_jti = NULL
        var reg = CreateRegistry();
        reg.UpsertNode(MakeNode("b2-old"));

        Assert.Equal(HeartbeatResult.Ok, reg.RotateHeartbeat("b2-old", null, "whatever", "jti-new", out _));
        Assert.Equal(HeartbeatResult.StaleToken, reg.RotateHeartbeat("b2-old", null, "whatever", "jti-x", out _));
    }

    [Fact]
    public void OldDatabase_GetsTheTokenColumnOnStart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"old-router-{Guid.NewGuid():N}.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE nodes (node_id TEXT PRIMARY KEY, host_url TEXT NOT NULL, capabilities_json TEXT NOT NULL,
                    workspace_modes_json TEXT NOT NULL, agent_card_json TEXT NOT NULL, status INTEGER NOT NULL,
                    last_seen_ms INTEGER NOT NULL, embedding BLOB NOT NULL);
                """;
            cmd.ExecuteNonQuery();
        }

        var reg = new NodeRegistryService(new RouterDb(path), _testDb.CreateConfiguration());
        reg.UpsertNode(MakeNode("b2-1"));
        reg.SetTokenJti("b2-1", "jti-1");
        Assert.Equal(HeartbeatResult.StaleToken, reg.RotateHeartbeat("b2-1", null, "other", "jti-2", out _));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    [Fact]
    public void GetLiveNode_OnlyForNodesThatAreNotOfflineAndHeartbeatedRecently()
    {
        var reg = CreateRegistry(timeoutSeconds: 90);
        reg.UpsertNode(MakeNode("fresh"));
        reg.UpsertNode(MakeNode("stale", lastSeen: DateTimeOffset.UtcNow.AddMinutes(-5)));
        reg.UpsertNode(MakeNode("off", NodeStatus.Offline));

        Assert.NotNull(reg.GetLiveNode("fresh"));
        Assert.Null(reg.GetLiveNode("stale"));
        Assert.Null(reg.GetLiveNode("off"));
        Assert.Null(reg.GetLiveNode("missing"));
    }
}
