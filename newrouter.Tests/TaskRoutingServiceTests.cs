using newrouter.data;
using newrouter.services;

namespace newrouter.Tests;

public class TaskRoutingServiceTests : IDisposable
{
    private readonly TestDbHelper _testDb = new();

    public void Dispose() => _testDb.Dispose();

    [Fact]
    public void RecordAndResolve_ReturnsMappedNodeId()
    {
        var svc = new TaskRoutingService(_testDb.Db);
        svc.RecordTaskRoute("task-1", "b2-1");

        Assert.Equal("b2-1", svc.ResolveNodeId("task-1"));
        Assert.Null(svc.ResolveNodeId("unknown"));
    }

    [Fact]
    public void RemoveRoutesForNode_OnlyRemovesMatchingNodeRoutes()
    {
        var svc = new TaskRoutingService(_testDb.Db);
        svc.RecordTaskRoute("t1", "b2-1");
        svc.RecordTaskRoute("t2", "b2-1");
        svc.RecordTaskRoute("t3", "b2-2");

        svc.RemoveRoutesForNode("b2-1");

        Assert.Null(svc.ResolveNodeId("t1"));
        Assert.Null(svc.ResolveNodeId("t2"));
        Assert.Equal("b2-2", svc.ResolveNodeId("t3"));
    }

    [Fact]
    public void TaskRoutesPersistAcrossNewServiceInstance()
    {
        var svc1 = new TaskRoutingService(_testDb.Db);
        Assert.True(svc1.RecordTaskRoute("task-persist", "b2-1", contextId: "ctx-1", callerNodeId: "a4-1"));

        var reopenedDb = new RouterDb(_testDb.DbPath);
        var svc2 = new TaskRoutingService(reopenedDb);

        var route = svc2.GetRoute("task-persist");
        Assert.NotNull(route);
        Assert.Equal("b2-1", route.NodeId);
        Assert.Equal("ctx-1", route.ContextId);
        Assert.Equal("a4-1", route.CallerNodeId);
    }

    [Fact]
    public void RecordTaskRoute_NeverOverwritesAnotherNodesOrCallersTask()
    {
        var svc = new TaskRoutingService(_testDb.Db);
        Assert.True(svc.RecordTaskRoute("t", "b2-1", callerNodeId: "alice"));

        Assert.False(svc.RecordTaskRoute("t", "b2-2", callerNodeId: "alice"));   // another node
        Assert.False(svc.RecordTaskRoute("t", "b2-1", callerNodeId: "mallory")); // another caller
        Assert.True(svc.RecordTaskRoute("t", "b2-1", callerNodeId: "alice"));    // same task again (multi-turn)

        var route = svc.GetRoute("t")!;
        Assert.Equal(("b2-1", "alice"), (route.NodeId, route.CallerNodeId));
    }
}
