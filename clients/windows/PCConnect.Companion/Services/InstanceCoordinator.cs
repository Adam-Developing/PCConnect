using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PCConnect.Companion.Services;

/// <summary>
/// Ensures only one <c>PCConnect.Companion.exe</c> runs in the current Windows
/// user session at a time.
///
/// - If an active instance from the same executable path is already running,
///   forwards a <c>SHOW</c> command over a session-scoped named pipe so the
///   existing console opens/focuses instead of spawning a second tray process
///   with duplicate overlapping reminder popups.
/// - If a stale user-session instance (from an older build without the control
///   pipe, or from a different executable path) is running, terminates it cleanly
///   before acquiring the session mutex.
/// </summary>
public sealed class InstanceCoordinator : IDisposable
{
    private const string ShowVerb = "SHOW";
    private const string AckReply = "OK";

    private readonly int _sessionId = Process.GetCurrentProcess().SessionId;
    private readonly int _currentPid = Environment.ProcessId;
    private readonly string _pipeName;
    private readonly string _mutexName;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _serverCts;

    public InstanceCoordinator()
    {
        _pipeName = $"PCConnect.Companion.Control.{_sessionId}";
        _mutexName = $@"Local\PCConnect.Companion.SingleInstance.{_sessionId}";
    }

    /// <summary>
    /// Returns <c>true</c> if this process is now the sole active companion in
    /// the current user session, or <c>false</c> if an existing healthy instance
    /// handled <c>SHOW</c> and this duplicate launch should exit immediately.
    /// </summary>
    public async Task<bool> EnsureSingleInstanceAsync()
    {
        var currentPath = Environment.ProcessPath;
        var peers = FindUserSessionPeers();

        if (peers.Count > 0)
        {
            var hasSamePathPeer = peers.Any(p =>
                !string.IsNullOrEmpty(currentPath) &&
                string.Equals(p.ExecutablePath, currentPath, StringComparison.OrdinalIgnoreCase));

            if (hasSamePathPeer && await TrySignalExistingInstanceAsync())
            {
                foreach (var (_, proc) in peers)
                {
                    proc.Dispose();
                }

                return false;
            }

            // Either the running peer is from a different path (e.g. old installed
            // build vs portable build) or an older build without the control pipe.
            // Stop it so two companions never run side-by-side popping duplicate alerts.
            foreach (var (_, proc) in peers)
            {
                using (proc)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(1500);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of stale user-session peer
                    }
                }
            }
        }

        _mutex = new Mutex(initiallyOwned: true, _mutexName, out _ownsMutex);
        if (!_ownsMutex)
        {
            try
            {
                _ownsMutex = _mutex.WaitOne(TimeSpan.FromSeconds(2));
            }
            catch (AbandonedMutexException)
            {
                _ownsMutex = true;
            }
        }

        return true;
    }

    public void StartListening(Action onShowRequested, ILogger? logger = null)
    {
        _serverCts = new CancellationTokenSource();
        var ct = _serverCts.Token;

        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(ct);

                    var buffer = new byte[64];
                    var read = await server.ReadAsync(buffer, ct);
                    var command = Encoding.UTF8.GetString(buffer, 0, read).Trim();

                    if (string.Equals(command, ShowVerb, StringComparison.OrdinalIgnoreCase))
                    {
                        var reply = Encoding.UTF8.GetBytes(AckReply);
                        await server.WriteAsync(reply, ct);
                        await server.FlushAsync(ct);
                        onShowRequested();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "Instance control pipe iteration ended");
                    try
                    {
                        await Task.Delay(150, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }, ct);
    }

    private async Task<bool> TrySignalExistingInstanceAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(450));
            await using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(350, cts.Token);

            var payload = Encoding.UTF8.GetBytes(ShowVerb);
            await client.WriteAsync(payload, cts.Token);
            await client.FlushAsync(cts.Token);

            var buffer = new byte[32];
            var read = await client.ReadAsync(buffer, cts.Token);
            var reply = Encoding.UTF8.GetString(buffer, 0, read).Trim();
            return string.Equals(reply, AckReply, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private List<(string? ExecutablePath, Process Process)> FindUserSessionPeers()
    {
        var results = new List<(string? ExecutablePath, Process Process)>();
        foreach (var proc in Process.GetProcessesByName("PCConnect.Companion"))
        {
            try
            {
                if (proc.Id == _currentPid || proc.SessionId != _sessionId)
                {
                    proc.Dispose();
                    continue;
                }

                string? path = null;
                try
                {
                    path = proc.MainModule?.FileName;
                }
                catch
                {
                    // Process path may be unreadable if already exiting
                }

                results.Add((path, proc));
            }
            catch
            {
                proc.Dispose();
            }
        }

        return results;
    }

    public void Dispose()
    {
        _serverCts?.Cancel();
        _serverCts?.Dispose();
        _serverCts = null;

        if (_mutex is not null)
        {
            try
            {
                if (_ownsMutex)
                {
                    _mutex.ReleaseMutex();
                }
            }
            catch
            {
                // Ignore thread-affinity release exceptions during shutdown
            }
            finally
            {
                _mutex.Dispose();
                _mutex = null;
                _ownsMutex = false;
            }
        }
    }
}
