using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace NodeWrapper;

/// <summary>
/// Supervises the wrapped native A2A server process when running in --exec single-container mode.
/// Launches the executable directly (no shell required), forwards termination signals, and stops
/// the wrapper host if the child exits unexpectedly.
/// </summary>
public sealed partial class ChildProcessSupervisor : IHostedService, IDisposable
{
    private readonly WrapperConfig _config;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<ChildProcessSupervisor> _logger;

    private Process? _process;
    private Task? _watchTask;
    private volatile bool _stopping;

    public int? ChildExitCode { get; private set; }

    public ChildProcessSupervisor(
        WrapperConfig config,
        IHostApplicationLifetime lifetime,
        ILogger<ChildProcessSupervisor> logger)
    {
        _config = config;
        _lifetime = lifetime;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_config.ExecCommand.Length == 0)
        {
            return Task.CompletedTask;
        }

        var psi = new ProcessStartInfo
        {
            FileName = _config.ExecCommand[0],
            UseShellExecute = false
        };

        for (var i = 1; i < _config.ExecCommand.Length; i++)
        {
            psi.ArgumentList.Add(_config.ExecCommand[i]);
        }

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start child process '{_config.ExecCommand[0]}'.");

        _logger.LogInformation(
            "Started wrapped A2A child process '{FileName}' (PID {Pid}).",
            psi.FileName, _process.Id);

        _watchTask = WatchChildAsync(_process);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        var proc = _process;
        if (proc is null)
        {
            return;
        }

        try
        {
            if (!proc.HasExited)
            {
                _logger.LogInformation("Stopping child process (PID {Pid})...", proc.Id);
                TrySendSigTerm(proc);

                using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                graceCts.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await proc.WaitForExitAsync(graceCts.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!proc.HasExited)
                    {
                        _logger.LogWarning("Child process (PID {Pid}) did not exit in time; killing tree.", proc.Id);
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync(CancellationToken.None);
                    }
                }
            }

            ChildExitCode = proc.ExitCode;
        }
        catch (InvalidOperationException)
        {
            // Already exited
        }
    }

    public void Dispose()
    {
        _process?.Dispose();
    }

    private async Task WatchChildAsync(Process proc)
    {
        try
        {
            await proc.WaitForExitAsync();
            ChildExitCode = proc.ExitCode;

            if (!_stopping)
            {
                _logger.LogError(
                    "Wrapped A2A child process (PID {Pid}) exited unexpectedly with code {ExitCode}; shutting down wrapper.",
                    proc.Id, proc.ExitCode);
                _lifetime.StopApplication();
            }
        }
        catch (Exception ex)
        {
            if (!_stopping)
            {
                _logger.LogError(ex, "Error monitoring child process; shutting down wrapper.");
                _lifetime.StopApplication();
            }
        }
    }

    private static void TrySendSigTerm(Process proc)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            const int SIGTERM = 15;
            _ = PosixKill(proc.Id, SIGTERM);
        }
        else
        {
            proc.Kill(entireProcessTree: true);
        }
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int PosixKill(int pid, int sig);
}
