using A2A;
using Moq;
using newrouter.models;
using newrouter.routes.mcpRoutes;
using newrouter.services;

namespace newrouter.Tests;

public class McpServerTests
{
    private static NodeModel MakeNode(string id, params string[] capabilities) =>
        new()
        {
            NodeId = id,
            HostUrl = $"http://{id}:8080",
            Capabilities = capabilities,
            AgentCard = new AgentCard { Name = id, Description = $"{id} agent" },
            Embedding = [1f, 0f]
        };

    [Fact]
    public async Task Discovery_GetNodes_FiltersByAuthAndCapability_AndRanks()
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(a => a.GetCallerTokenOrThrow()).Returns("caller-tok");
        auth.Setup(a => a.FilterNodesAsync("caller-tok", It.IsAny<IReadOnlyList<string>>(), "read", It.IsAny<CancellationToken>()))
            .ReturnsAsync(["b2-1"]);

        var registry = LiveRegistry();
        registry.Setup(r => r.GetActiveNodes()).Returns([
            MakeNode("b2-1", "git"),
            MakeNode("b2-2", "git"),
            MakeNode("b2-3", "files")
        ]);

        var embed = new Mock<IEmbeddingService>();
        embed.Setup(e => e.ComputeTextEmbedding("find git")).Returns([1f, 0f]);
        embed.Setup(e => e.CosineSimilarity(It.IsAny<float[]>(), It.IsAny<float[]>())).Returns(0.9);

        var results = await DiscoveryMcpServer.GetNodesAsync(
            auth.Object, registry.Object, embed.Object, "find git", capability_filter: "git");

        Assert.Single(results);
        Assert.Equal("b2-1", results[0].Node.NodeId);
    }

    [Fact]
    public async Task Discovery_GetNode_Denied_ThrowsUnauthorized()
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(a => a.EnsurePermissionAsync("b2-1", "read", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("denied"));

        var registry = LiveRegistry();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            DiscoveryMcpServer.GetNodeAsync(auth.Object, registry.Object, "b2-1"));
    }

    /// <summary>A registry mock where every known node is live (heartbeating).</summary>
    private static Mock<INodeRegistryService> LiveRegistry()
    {
        var registry = new Mock<INodeRegistryService>();
        registry.Setup(r => r.GetLiveNode(It.IsAny<string>())).Returns((string id) => registry.Object.GetNode(id));
        return registry;
    }

    private static Mock<IAuthService> AuthAs(string callerId)
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(a => a.AuthorizeCallerAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(callerId);
        return auth;
    }

    private static System.Text.Json.JsonElement Json(object o) => System.Text.Json.JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task Task_SendTask_RecordsRoute_AndGetTaskResolvesIt()
    {
        var auth = AuthAs("a4-1");
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));

        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        var proxy = new Mock<IA2AProxyService>();
        var sendResponse = System.Text.Json.JsonSerializer.SerializeToElement(new { id = "task-99", status = "SUBMITTED" });
        proxy.Setup(p => p.SendMessageAsync("b2-1", "http://b2-1:8080", It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sendResponse);

        var msg = System.Text.Json.JsonSerializer.SerializeToElement(new { role = "user" });
        var result = await TaskMcpServer.SendTaskAsync(
            auth.Object, registry.Object, routing, proxy.Object, "b2-1", msg);

        Assert.Equal("task-99", result.GetProperty("id").GetString());
        Assert.Equal("b2-1", routing.ResolveNodeId("task-99"));
        Assert.Equal("a4-1", routing.GetRoute("task-99")!.CallerNodeId);
    }

    [Fact]
    public async Task Task_SendTask_NodeAnsweringWithAnotherCallersTaskId_IsRefusedAndRouteKept()
    {
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        routing.RecordTaskRoute("victim-task", "b2-1", callerNodeId: "alice");

        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("evil")).Returns(MakeNode("evil"));
        var proxy = new Mock<IA2AProxyService>();
        proxy.Setup(p => p.SendMessageAsync("evil", It.IsAny<string>(), It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new { id = "victim-task", status = new { state = "completed" } }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => TaskMcpServer.SendTaskAsync(
            AuthAs("mallory").Object, registry.Object, routing, proxy.Object, "evil", Json(new { role = "user" })));

        Assert.Equal(("b2-1", "alice"), (routing.GetRoute("victim-task")!.NodeId, routing.GetRoute("victim-task")!.CallerNodeId));
    }

    [Fact]
    public async Task Task_SendTask_ContinuingSomeoneElsesTask_IsRefusedBeforeReachingTheNode()
    {
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        routing.RecordTaskRoute("victim-task", "b2-1", callerNodeId: "alice");
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode(It.IsAny<string>())).Returns((string id) => MakeNode(id));
        var proxy = new Mock<IA2AProxyService>();

        foreach (var node in new[] { "b2-1", "b2-2" })
        {
            await Assert.ThrowsAsync<KeyNotFoundException>(() => TaskMcpServer.SendTaskAsync(
                AuthAs("mallory").Object, registry.Object, routing, proxy.Object, node,
                Json(new { role = "user", taskId = "victim-task" })));
        }

        proxy.Verify(p => p.SendMessageAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Task_SendTask_OwnerMayContinueTheirTask()
    {
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        routing.RecordTaskRoute("t1", "b2-1", callerNodeId: "alice");
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));
        var proxy = new Mock<IA2AProxyService>();
        proxy.Setup(p => p.SendMessageAsync("b2-1", It.IsAny<string>(), It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Json(new { id = "t1" }));

        var result = await TaskMcpServer.SendTaskAsync(
            AuthAs("alice").Object, registry.Object, routing, proxy.Object, "b2-1", Json(new { role = "user", taskId = "t1" }));

        Assert.Equal("t1", result.GetProperty("id").GetString());
    }

    [Fact]
    public async Task Task_GetAndCancel_OtherCallersTask_LooksLikeAnUnknownTask()
    {
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        routing.RecordTaskRoute("t1", "b2-1", callerNodeId: "alice");
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));
        var proxy = new Mock<IA2AProxyService>();

        var get = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            TaskMcpServer.GetTaskAsync(AuthAs("mallory").Object, registry.Object, routing, proxy.Object, "t1"));
        var unknown = await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            TaskMcpServer.GetTaskAsync(AuthAs("mallory").Object, registry.Object, routing, proxy.Object, "nope"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            TaskMcpServer.CancelTaskAsync(AuthAs("mallory").Object, registry.Object, routing, proxy.Object, "t1"));

        Assert.Equal(unknown.Message.Replace("nope", "t1"), get.Message);
        proxy.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Task_GetTask_UnknownTaskId_ThrowsKeyNotFound()
    {
        var auth = new Mock<IAuthService>();
        var registry = LiveRegistry();
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        var proxy = new Mock<IA2AProxyService>();

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            TaskMcpServer.GetTaskAsync(auth.Object, registry.Object, routing, proxy.Object, "missing-task"));
    }

    [Fact]
    public async Task Admin_PromoteAndDelete_RequireConfirmTrue()
    {
        var auth = new Mock<IAuthService>();
        var registry = LiveRegistry();
        var routing = new Mock<ITaskRoutingService>();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            AdminMcpServer.PromoteNodeAsync(auth.Object, "b2-1", confirm: false));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            AdminMcpServer.DeleteNodeAsync(auth.Object, registry.Object, routing.Object, "b2-1", confirm: false));

        auth.Verify(a => a.PromoteNodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        auth.Verify(a => a.DeleteNodeAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Admin_DeleteNode_Confirmed_EvictsNodeAndRoutes()
    {
        var auth = new Mock<IAuthService>();
        auth.Setup(a => a.DeleteNodeAsync("b2-1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = LiveRegistry();
        var routing = new Mock<ITaskRoutingService>();

        var deleted = await AdminMcpServer.DeleteNodeAsync(
            auth.Object, registry.Object, routing.Object, "b2-1", confirm: true);

        Assert.True(deleted);
        registry.Verify(r => r.EvictNode("b2-1"), Times.Once);
        routing.Verify(t => t.RemoveRoutesForNode("b2-1"), Times.Once);
    }

    [Fact]
    public async Task Task_SendTaskStream_StreamsEventsAndRecordsTaskId()
    {
        var auth = AuthAs("a4-1");
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));

        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        var proxy = new Mock<IA2AProxyService>();
        proxy.Setup(p => p.SendStreamingMessageAsync("b2-1", "http://b2-1:8080", It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns(GetFakeSseLinesAsync());

        var msg = System.Text.Json.JsonSerializer.SerializeToElement(new { role = "user" });
        var lines = new List<string>();
        await foreach (var line in TaskMcpServer.SendTaskStreamAsync(
            auth.Object, registry.Object, routing, proxy.Object, "b2-1", msg))
        {
            lines.Add(line);
        }

        Assert.Equal(2, lines.Count);
        Assert.Equal("b2-1", routing.ResolveNodeId("task-stream-1"));
    }

    [Fact]
    public async Task Task_SendTaskStream_JsonRpcEnvelopeIdIsNotTakenAsTaskId()
    {
        var registry = LiveRegistry();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));
        using var testDb = new TestDbHelper();
        var routing = new TaskRoutingService(testDb.Db);
        var proxy = new Mock<IA2AProxyService>();
        proxy.Setup(p => p.SendStreamingMessageAsync("b2-1", It.IsAny<string>(), It.IsAny<System.Text.Json.JsonElement>(), It.IsAny<CancellationToken>()))
            .Returns(EnvelopeSseLinesAsync());

        await foreach (var _ in TaskMcpServer.SendTaskStreamAsync(
            AuthAs("a4-1").Object, registry.Object, routing, proxy.Object, "b2-1", Json(new { role = "user" }))) { }

        Assert.Null(routing.GetRoute("rpc-request-1"));
        Assert.Equal("b2-1", routing.ResolveNodeId("real-task"));
    }

    private static async IAsyncEnumerable<string> EnvelopeSseLinesAsync()
    {
        yield return "data: {\"jsonrpc\":\"2.0\",\"id\":\"rpc-request-1\",\"result\":{\"kind\":\"task\",\"id\":\"real-task\"}}";
        await Task.Yield();
        yield return "data: {\"jsonrpc\":\"2.0\",\"id\":\"rpc-request-1\",\"result\":{\"kind\":\"status-update\",\"taskId\":\"real-task\"}}";
    }

    private static async IAsyncEnumerable<string> GetFakeSseLinesAsync()
    {
        yield return "data: {\"taskId\":\"task-stream-1\",\"status\":\"WORKING\"}";
        await Task.Yield();
        yield return "data: {\"taskId\":\"task-stream-1\",\"status\":\"COMPLETED\"}";
    }

    [Fact]
    public async Task Task_SendTask_ToAnOfflineNode_FailsFastWithoutCallingIt()
    {
        var registry = new Mock<INodeRegistryService>();
        registry.Setup(r => r.GetNode("b2-1")).Returns(MakeNode("b2-1"));
        registry.Setup(r => r.GetLiveNode("b2-1")).Returns((NodeModel?)null);   // no recent heartbeat
        using var testDb = new TestDbHelper();
        var proxy = new Mock<IA2AProxyService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => TaskMcpServer.SendTaskAsync(
            AuthAs("a4-1").Object, registry.Object, new TaskRoutingService(testDb.Db), proxy.Object, "b2-1", Json(new { role = "user" })));
        Assert.Contains("offline", ex.Message);
        proxy.VerifyNoOtherCalls();
    }
}
