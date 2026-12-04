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
        svc1.RecordTaskRoute("task-persist", "b2-1", contextId: "ctx-1", callerNodeId: "a4-1");
        // Verify upsert overwrites cleanly for same taskId
        svc1.RecordTaskRoute("task-persist", "b2-2", contextId: "ctx-2", callerNodeId: "a4-1");

        var reopenedDb = new RouterDb(_testDb.DbPath);
        var svc2 = new TaskRoutingService(reopenedDb);

        Assert.Equal("b2-2", svc2.ResolveNodeId("task-persist"));
    }
}
