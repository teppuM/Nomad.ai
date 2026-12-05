using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Client-side <see cref="ISessionHost"/> backed by a local <c>Nomad.Daemon</c> process over a
/// named pipe. Normal window close calls <see cref="DetachAsync"/> to leave active sessions running
/// in the daemon; <see cref="ShutdownAllAsync"/> stops the daemon and all sessions.
/// </summary>
public sealed class DaemonSessionHost : ISessionHost
{
    private readonly string _pipeName;
    private readonly Func<bool>? _autoStarter;
    private readonly ConcurrentDictionary<string, DaemonSessionRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<DaemonResponse>> _pending = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private NamedPipeClientStream? _pipe;
    private StreamWriter? _writer;
    private CancellationTokenSource? _readCts;
    private Task? _readLoop;
    private long _nextId;
    private bool _disposed;
    private volatile bool _expectedClose;

    public DaemonSessionHost(string pipeName, Func<bool>? autoStarter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _autoStarter = autoStarter;
    }

    public bool IsExternalHost => true;

    public DaemonHelloPayload? ServerInfo { get; private set; }

    /// <summary>Raised whenever the daemon pushes an updated Hub state snapshot.</summary>
    public event Action<DaemonHubState, string?>? HubStateChanged;

    /// <summary>Raised when a daemon-hosted chat calls <c>notify</c>.</summary>
    public event Action<DaemonNotifyPayload>? NotifyRequested;

    /// <summary>Raised when a daemon-hosted chat calls <c>send_file</c>.</summary>
    public event Action<DaemonShowFilePayload>? ShowFileRequested;

    /// <summary>Raised when any daemon-hosted session starts, receives a prompt, finishes a turn, or exits.</summary>
    public event Action<DaemonSessionActivityPayload>? SessionActivityReceived;

    public async Task<DaemonHubState> GetHubStateAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new DaemonRequest { Method = "get_hub_state" }, cancellationToken).ConfigureAwait(false);
        return resp.HubState ?? new DaemonHubState();
    }

    public async Task<DaemonSessionSyncInfo> GetSessionSyncStatusAsync(string backend, string sessionId, CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new DaemonRequest { Method = "get_session_sync", Backend = backend, Key = sessionId }, cancellationToken).ConfigureAwait(false);
        return resp.SessionSync ?? new DaemonSessionSyncInfo(0, "");
    }

    public async Task<DaemonHubState> ReloadHubAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new DaemonRequest { Method = "hub_reload" }, cancellationToken).ConfigureAwait(false);
        return resp.HubState ?? new DaemonHubState();
    }

    public async Task HubSyncNowAsync(CancellationToken cancellationToken = default)
    {
        await SendAsync(new DaemonRequest { Method = "hub_sync_now" }, cancellationToken).ConfigureAwait(false);
    }

    public async Task HubDeleteSessionAsync(string backend, string sessionId, CancellationToken cancellationToken = default)
    {
        await SendAsync(new DaemonRequest { Method = "hub_delete_session", Backend = backend, Key = sessionId }, cancellationToken).ConfigureAwait(false);
    }

    public ISessionRuntime GetOrCreate(string key, string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var normalized = Agents.AgentBackends.Normalize(backend);
        if (_runtimes.TryGetValue(key, out var existing))
        {
            if (string.Equals(existing.Backend, normalized, StringComparison.Ordinal))
            {
                return existing;
            }

            var replacement = new DaemonSessionRuntime(this, key, normalized);
            if (_runtimes.TryUpdate(key, replacement, existing))
            {
                return replacement;
            }
        }

        return _runtimes.GetOrAdd(key, k => new DaemonSessionRuntime(this, k, normalized));
    }

    public ISessionRuntime? Find(string key) =>
        _runtimes.TryGetValue(key, out var runtime) ? runtime : null;

    public ISessionRuntime? FindBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        DaemonSessionRuntime? fallback = null;
        foreach (var runtime in _runtimes.Values)
        {
            if (string.Equals(runtime.SessionId, sessionId, StringComparison.Ordinal))
            {
                if (runtime.IsProcessRunning)
                {
                    return runtime;
                }

                fallback ??= runtime;
            }
        }

        return fallback;
    }

    public IReadOnlyList<SessionSnapshot> ListSnapshots() =>
        _runtimes.Values.Select(r => r.GetSnapshot()).ToList();

    /// <summary>
    /// Connects to the daemon (auto-starting it if configured) and verifies protocol compatibility.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_pipe is { IsConnected: true })
        {
            return;
        }

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pipe is { IsConnected: true })
            {
                return;
            }

            await ClosePipeAsync().ConfigureAwait(false);

            var pipe = await ConnectPipeWithAutoStartAsync(cancellationToken).ConfigureAwait(false);
            var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16_384, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };

            var cts = new CancellationTokenSource();
            _expectedClose = false;
            _pipe = pipe;
            _writer = writer;
            _readCts = cts;
            _readLoop = Task.Run(() => ReadLoopAsync(pipe, cts.Token), CancellationToken.None);

            try
            {
                var hello = await SendCoreAsync(new DaemonRequest { Method = "hello" }, cancellationToken).ConfigureAwait(false);
                if (hello.Hello is not { } info)
                {
                    await ClosePipeAsync().ConfigureAwait(false);
                    throw new InvalidOperationException("Nomad.Daemon did not return a handshake response.");
                }

                if (info.ProtocolVersion != DaemonProtocol.ProtocolVersion)
                {
                    await ClosePipeAsync().ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"Nomad.Daemon protocol version {info.ProtocolVersion} does not match expected version {DaemonProtocol.ProtocolVersion}. Restart the daemon to update it.");
                }

                ServerInfo = info;
            }
            catch
            {
                await ClosePipeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>
    /// Queries the daemon for all currently active sessions and registers local proxy runtimes for them.
    /// </summary>
    public async Task<IReadOnlyList<SessionSnapshot>> FetchRemoteSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new DaemonRequest { Method = "list_sessions" }, cancellationToken).ConfigureAwait(false);
        var summaries = response.Sessions ?? [];
        var snapshots = new List<SessionSnapshot>(summaries.Count);
        foreach (var summary in summaries)
        {
            var snapshot = summary.ToSnapshot();
            snapshots.Add(snapshot);
            _runtimes.AddOrUpdate(
                summary.Key,
                k => new DaemonSessionRuntime(this, k, summary.Backend, snapshot),
                (_, existing) =>
                {
                    existing.ApplySnapshot(snapshot);
                    return existing;
                });
        }

        return snapshots;
    }

    /// <summary>
    /// Subscribes to a session already running in the daemon and returns its snapshot with buffered
    /// in-flight events.
    /// </summary>
    public async Task<(DaemonSessionRuntime Runtime, SessionSnapshot Snapshot)> AttachAsync(
        string key,
        string backend,
        long afterSequence = 0,
        CancellationToken cancellationToken = default)
    {
        var runtime = (DaemonSessionRuntime)GetOrCreate(key, backend);
        try
        {
            var snapshot = await runtime.SubscribeAsync(afterSequence, attachOnly: true, cancellationToken).ConfigureAwait(false);
            return (runtime, snapshot);
        }
        catch
        {
            if (!runtime.IsProcessRunning)
            {
                _runtimes.TryRemove(new KeyValuePair<string, DaemonSessionRuntime>(key, runtime));
            }

            throw;
        }
    }

    public async Task RemoveAsync(string key)
    {
        _runtimes.TryRemove(key, out _);
        if (_pipe is { IsConnected: true })
        {
            try
            {
                await SendCoreAsync(new DaemonRequest { Method = "remove_session", Key = key }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    /// Closes the pipe connection while leaving <c>Nomad.Daemon</c> and all active agent turns running.
    /// </summary>
    public async Task DetachAsync()
    {
        _expectedClose = true;
        _runtimes.Clear();
        await ClosePipeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Tells <c>Nomad.Daemon</c> to stop all active sessions and exit, notifies any attached proxies
    /// so their view models cleanly reset, and closes the connection.
    /// </summary>
    public async Task ShutdownAllAsync()
    {
        _expectedClose = true;
        if (_pipe is { IsConnected: true })
        {
            try
            {
                await SendCoreAsync(new DaemonRequest { Method = "shutdown_daemon" }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var runtimes = _runtimes.Values.ToList();
        _runtimes.Clear();
        await ClosePipeAsync().ConfigureAwait(false);
        foreach (var runtime in runtimes)
        {
            runtime.OnTransportDisconnected(expected: true);
        }
    }

    /// <summary>
    /// Checks whether a daemon is currently listening on <paramref name="pipeName"/> without auto-starting one.
    /// </summary>
    public static async Task<bool> IsDaemonRunningAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        await using var probe = new DaemonSessionHost(pipeName, autoStarter: null);
        try
        {
            await probe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Connects to an already-running daemon on <paramref name="pipeName"/> and shuts it down, if one is running.
    /// </summary>
    public static async Task<bool> TryStopRunningDaemonAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        await using var client = new DaemonSessionHost(pipeName, autoStarter: null);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await client.ShutdownAllAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DetachAsync().ConfigureAwait(false);
        _connectGate.Dispose();
        _writeGate.Dispose();
    }

    internal async Task<DaemonResponse> SendAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (!_disposed && !_expectedClose)
        {
            // Pipe broke between ConnectAsync and WriteLineAsync (for example, daemon restarted);
            // drop the dead pipe, reconnect once, and retry.
            await ClosePipeAsync().ConfigureAwait(false);
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
            return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<DaemonResponse> SendCoreAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var stamped = request with { Id = id };
        var tcs = new TaskCompletionSource<DaemonResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.TrySetCanceled(cancellationToken);
            }
        });

        try
        {
            var json = JsonSerializer.Serialize(stamped, DaemonJsonContext.Default.DaemonRequest);
            await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_writer is null || _pipe is not { IsConnected: true })
                {
                    throw new IOException("Not connected to Nomad.Daemon.");
                }

                await _writer.WriteLineAsync(json).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }

            var response = await tcs.Task.ConfigureAwait(false);
            if (!response.Ok)
            {
                throw new InvalidOperationException(response.Error ?? $"Daemon request '{request.Method}' failed.");
            }

            return response;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    private async Task<NamedPipeClientStream> ConnectPipeWithAutoStartAsync(CancellationToken ct)
    {
        var pipe = await TryConnectOnceAsync(timeoutMs: 300, ct).ConfigureAwait(false);
        if (pipe is not null)
        {
            return pipe;
        }

        if (_autoStarter is null || !_autoStarter())
        {
            throw new IOException($"Could not connect to Nomad.Daemon on pipe '{_pipeName}'.");
        }

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            pipe = await TryConnectOnceAsync(timeoutMs: 250, ct).ConfigureAwait(false);
            if (pipe is not null)
            {
                return pipe;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"Nomad.Daemon did not start listening on pipe '{_pipeName}' in time.");
    }

    private async Task<NamedPipeClientStream?> TryConnectOnceAsync(int timeoutMs, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            return pipe;
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            return null;
        }
        catch (IOException)
        {
            pipe.Dispose();
            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                DaemonServerFrame? frame;
                try
                {
                    frame = JsonSerializer.Deserialize(line, DaemonJsonContext.Default.DaemonServerFrame);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (frame is null)
                {
                    continue;
                }

                if (frame.Kind == "response" && frame.Response is { } response)
                {
                    if (_pending.TryRemove(response.Id, out var tcs))
                    {
                        tcs.TrySetResult(response);
                    }
                }
                else if (frame.Kind == "event" && frame.Key is { } key && frame.Event is { } wire)
                {
                    if (_runtimes.TryGetValue(key, out var runtime))
                    {
                        runtime.DeliverWireEvent(wire);
                    }
                }
                else if (frame.Kind == "hub_state" && frame.HubState is { } hubState)
                {
                    HubStateChanged?.Invoke(hubState, frame.SyncedSessionId);
                }
                else if (frame.Kind == "notify" && frame.Notify is { } notify)
                {
                    NotifyRequested?.Invoke(notify);
                }
                else if (frame.Kind == "show_file" && frame.ShowFile is { } showFile)
                {
                    ShowFileRequested?.Invoke(showFile);
                }
                else if (frame.Kind == "session_activity" && frame.SessionActivity is { } activity)
                {
                    SessionActivityReceived?.Invoke(activity);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            // NamedPipeClientStream.IsConnected can stay true after server EOF until a write fails;
            // clear the dead pipe immediately so the next ConnectAsync establishes a fresh connection.
            if (ReferenceEquals(_pipe, pipe))
            {
                await _writeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (ReferenceEquals(_pipe, pipe))
                    {
                        var deadWriter = _writer;
                        _writer = null;
                        _pipe = null;
                        if (deadWriter is not null)
                        {
                            try { deadWriter.Dispose(); }
                            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                        }

                        try { pipe.Dispose(); }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }

            foreach (var (id, tcs) in _pending.ToArray())
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    removed.TrySetException(new IOException("Connection to Nomad.Daemon was closed."));
                }
            }

            if (!_expectedClose && !_disposed)
            {
                var runtimes = _runtimes.Values.ToList();
                _runtimes.Clear();
                foreach (var runtime in runtimes)
                {
                    runtime.OnTransportDisconnected(expected: false);
                }
            }
        }
    }

    private async Task ClosePipeAsync()
    {
        if (_readCts is { } cts)
        {
            _readCts = null;
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var writer = _writer;
            var pipe = _pipe;
            _writer = null;
            _pipe = null;

            if (writer is not null)
            {
                try
                {
                    writer.Dispose();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }

            if (pipe is not null)
            {
                try
                {
                    pipe.Dispose();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }
        }
        finally
        {
            _writeGate.Release();
        }

        if (_readLoop is { } loop)
        {
            _readLoop = null;
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }
}
