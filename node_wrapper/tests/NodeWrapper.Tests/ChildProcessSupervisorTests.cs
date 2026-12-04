using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace NodeWrapper.Tests;

public class ChildProcessSupervisorTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource StopCalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => StopCalled.TrySetResult();
    }

    [Fact]
    public async Task ChildExitsUnexpectedly_StopsApplicationAndRecordsExitCode()
    {
        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8000",
            NodePublicUrl = "http://node:9000",
            ExecCommand = ["/bin/sh", "-c", "exit 7"]
        };

        var lifetime = new FakeLifetime();
        using var supervisor = new ChildProcessSupervisor(cfg, lifetime, NullLogger<ChildProcessSupervisor>.Instance);

        await supervisor.StartAsync(CancellationToken.None);
        await lifetime.StopCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(7, supervisor.ChildExitCode);
    }

    [Fact]
    public async Task StopAsync_TerminatesRunningChildCleanly()
    {
        var cfg = new WrapperConfig
        {
            RouterUrl = "http://router.local",
            UpstreamA2AUrl = "http://127.0.0.1:8000",
            NodePublicUrl = "http://node:9000",
            ExecCommand = ["/bin/sh", "-c", "sleep 30"]
        };

        var lifetime = new FakeLifetime();
        using var supervisor = new ChildProcessSupervisor(cfg, lifetime, NullLogger<ChildProcessSupervisor>.Instance);

        await supervisor.StartAsync(CancellationToken.None);
        await supervisor.StopAsync(CancellationToken.None);

        Assert.NotNull(supervisor.ChildExitCode);
        Assert.False(lifetime.StopCalled.Task.IsCompleted);
    }
}
