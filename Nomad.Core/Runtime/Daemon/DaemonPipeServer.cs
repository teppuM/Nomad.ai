using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Hub;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Exposes an <see cref="ISessionHost"/> over a local named pipe (Windows named pipe; Unix domain
/// socket on Linux/macOS through .NET's pipe implementation).
/// </summary>
public sealed class DaemonPipeServer : IAsyncDisposable
{
    private readonly ISessionHost _host;
    private readonly string _pipeName;
    private readonly Action? _onShutdownRequested;
    private readonly DaemonHubService? _hub;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();
    private readonly ConcurrentDictionary<string, (SessionRuntime Runtime, Action<SessionEventEnvelope> Handler)> _runtimeWatchers = new(StringComparer.Ordinal);
    private long _nextClientId;
    private Task? _acceptLoop;
    private int _disposed;

    public DaemonPipeServer(
        ISessionHost host,
        string pipeName,
        Action? onShutdownRequested = null,
        DaemonHubService? hub = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _host = host;
        _pipeName = pipeName;
        _onShutdownRequested = onShutdownRequested;
        _hub = hub;
        if (_hub is not null)
        {
            _hub.StateChanged += OnHubStateChanged;
        }

        if (_host is SessionHost localHost)
        {
            localHost.SessionCreated += WatchRuntime;
            localHost.SessionRemoved += UnwatchRuntime;
            foreach (var existing in localHost.ListRuntimes())
            {
                WatchRuntime(existing);
            }
        }
    }

    private void WatchRuntime(SessionRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Action<SessionEventEnvelope> handler = env =>
        {
            if (env.Event is SessionStartedEvent or TurnStartedEvent or TurnResumedEvent or RemotePromptEvent or TurnCompletedEvent or ProcessExitedEvent)
            {
                BroadcastSessionActivity(runtime);
            }
        };

        var entry = (runtime, handler);
        if (_runtimeWatchers.TryAdd(runtime.Key, entry))
        {
            runtime.EnvelopedEventReceived += handler;
        }
        else if (_runtimeWatchers.TryGetValue(runtime.Key, out var existing) && !ReferenceEquals(existing.Runtime, runtime))
        {
            existing.Runtime.EnvelopedEventReceived -= existing.Handler;
            _runtimeWatchers[runtime.Key] = entry;
            runtime.EnvelopedEventReceived += handler;
        }
    }

    private void UnwatchRuntime(SessionRuntime runtime)
    {
        if (_runtimeWatchers.TryRemove(runtime.Key, out var entry))
        {
            entry.Runtime.EnvelopedEventReceived -= entry.Handler;
        }
    }

    private void BroadcastSessionActivity(SessionRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) != 0 || _clients.IsEmpty)
        {
            return;
        }

        var snapshot = runtime.GetSnapshot();
        var frame = new DaemonServerFrame
        {
            Kind = "session_activity",
            SessionActivity = new DaemonSessionActivityPayload(
                snapshot.Key,
                snapshot.Backend,
                snapshot.SessionId,
                snapshot.WorkingDirectory,
                snapshot.IsProcessRunning,
                snapshot.IsTurnRunning,
                snapshot.LastActivityUtc),
        };

        foreach (var (_, client) in _clients)
        {
            client.PostFrame(frame);
        }
    }

    internal DaemonHubService? Hub => _hub;

    private void OnHubStateChanged(DaemonHubState state, string? syncedSessionId)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var frame = new DaemonServerFrame
        {
            Kind = "hub_state",
            HubState = state,
            SyncedSessionId = syncedSessionId,
        };

        foreach (var (_, client) in _clients)
        {
            client.PostFrame(frame);
        }
    }

    public bool BroadcastNotify(string key, string? sessionId, string title, string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var frame = new DaemonServerFrame
        {
            Kind = "notify",
            Notify = new DaemonNotifyPayload(key, sessionId, title, message),
        };

        var delivered = false;
        foreach (var (_, client) in _clients)
        {
            client.PostFrame(frame);
            delivered = true;
        }

        return delivered;
    }

    public bool BroadcastShowFile(string key, string? sessionId, string path, string? caption)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var frame = new DaemonServerFrame
        {
            Kind = "show_file",
            ShowFile = new DaemonShowFilePayload(key, sessionId, path, caption),
        };

        var delivered = false;
        foreach (var (_, client) in _clients)
        {
            client.PostFrame(frame);
            delivered = true;
        }

        return delivered;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (_acceptLoop is not null)
        {
            return;
        }

        // Create the first listening pipe synchronously so immediate callers never race the thread pool.
        var initialPipe = CreateServerPipe();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(initialPipe, _cts.Token));
    }

    private NamedPipeServerStream CreateServerPipe() => new(
        _pipeName,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptLoopAsync(NamedPipeServerStream? initialPipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = initialPipe ?? CreateServerPipe();
                initialPipe = null;

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var clientId = Interlocked.Increment(ref _nextClientId);
                var conn = new ClientConnection(clientId, pipe, _host, this);
                _clients[clientId] = conn;
                _ = Task.Run(() => RunClientAsync(conn, ct), CancellationToken.None);
                pipe = null; // Ownership transferred to ClientConnection.
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception)
            {
                pipe?.Dispose();
                if (!ct.IsCancellationRequested)
                {
                    await Task.Delay(50, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task RunClientAsync(ClientConnection conn, CancellationToken ct)
    {
        try
        {
            await conn.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _clients.TryRemove(conn.Id, out _);
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal void RequestShutdown() => _onShutdownRequested?.Invoke();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_hub is not null)
        {
            _hub.StateChanged -= OnHubStateChanged;
        }

        if (_host is SessionHost localHost)
        {
            localHost.SessionCreated -= WatchRuntime;
            localHost.SessionRemoved -= UnwatchRuntime;
        }

        foreach (var (_, entry) in _runtimeWatchers)
        {
            entry.Runtime.EnvelopedEventReceived -= entry.Handler;
        }

        _runtimeWatchers.Clear();

        await _cts.CancelAsync().ConfigureAwait(false);

        // Unblock WaitForConnectionAsync on platforms where cancellation doesn't immediately interrupt it.
        if (_acceptLoop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var clients = _clients.Values.ToList();
        _clients.Clear();
        await Task.WhenAll(clients.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class ClientConnection : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly ISessionHost _host;
        private readonly DaemonPipeServer _server;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly ConcurrentDictionary<string, (ISessionRuntime Runtime, Action<SessionEventEnvelope> Handler)> _subscriptions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);
        private int _disposed;

        public ClientConnection(long id, NamedPipeServerStream pipe, ISessionHost host, DaemonPipeServer server)
        {
            Id = id;
            _pipe = pipe;
            _host = host;
            _server = server;
            _writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16_384, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
        }

        public long Id { get; }

        public async Task RunAsync(CancellationToken ct)
        {
            using var reader = new StreamReader(_pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                DaemonRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize(line, DaemonJsonContext.Default.DaemonRequest);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (request is null)
                {
                    continue;
                }

                // Dispatch each request concurrently so a slow StartAsync or GenerateTitleAsync never blocks
                // other requests (like InterruptAsync or RespondAsync) on the same pipe.
                _ = Task.Run(() => HandleRequestAsync(request, ct), CancellationToken.None);
            }
        }

        private async Task HandleRequestAsync(DaemonRequest req, CancellationToken ct)
        {
            SemaphoreSlim? gate = null;
            if (req.Key is { Length: > 0 } key && RequiresSessionOrder(req.Method))
            {
                gate = _sessionGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }

            DaemonResponse response;
            try
            {
                response = await ExecuteAsync(req, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new DaemonResponse { Id = req.Id, Ok = false, Error = ex.Message };
            }
            finally
            {
                gate?.Release();
            }

            await WriteFrameAsync(new DaemonServerFrame { Kind = "response", Response = response }, ct).ConfigureAwait(false);
        }

        private static bool RequiresSessionOrder(string method) => method is
            "send_prompt" or "steer" or "respond" or "set_model" or "set_permission_mode"
            or "set_effort" or "set_fast_mode" or "set_workflow_settings" or "stop_task"
            or "background_task" or "rename" or "stop_session" or "remove_session";

        private async Task<DaemonResponse> ExecuteAsync(DaemonRequest req, CancellationToken ct)
        {
            switch (req.Method)
            {
                case "hello":
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        Hello = new DaemonHelloPayload(
                            DaemonProtocol.ProtocolVersion,
                            typeof(DaemonPipeServer).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                            Environment.ProcessId),
                    };

                case "list_sessions":
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        Sessions = _host.ListSnapshots().Select(DaemonSessionSummary.FromSnapshot).ToList(),
                    };

                case "get_snapshot":
                {
                    var runtime = RequireRuntime(req.Key);
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        Snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot(req.AfterSequence)),
                    };
                }

                case "subscribe":
                {
                    var key = RequireKey(req.Key);
                    var runtime = req.Flag == true || req.Backend is null
                        ? RequireRuntime(key)
                        : _host.GetOrCreate(key, req.Backend);
                    SubscribeRuntime(runtime);
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        Snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot(req.AfterSequence)),
                    };
                }

                case "unsubscribe":
                {
                    var key = RequireKey(req.Key);
                    UnsubscribeRuntime(key);
                    return new DaemonResponse { Id = req.Id };
                }

                case "ensure_started":
                {
                    var key = RequireKey(req.Key);
                    var backend = req.Backend ?? throw new InvalidOperationException("Missing backend.");
                    var options = req.Options ?? throw new InvalidOperationException("Missing start options.");
                    var runtime = _host.GetOrCreate(key, backend);
                    SubscribeRuntime(runtime);
                    if (req.ForceRestart)
                    {
                        runtime.RequestRestart();
                    }

                    var startedFresh = await runtime.EnsureStartedAsync(
                        options,
                        req.HasBackgroundWork,
                        isForkSourceRunning: sid => _host.FindBySessionId(sid)?.IsProcessRunning == true,
                        cancellationToken: ct).ConfigureAwait(false);

                    var snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot());
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        StartResult = new DaemonStartResult(startedFresh, runtime.ProcessGeneration, snapshot),
                    };
                }

                case "send_prompt":
                {
                    var runtime = RequireRuntime(req.Key);
                    await runtime.SendPromptAsync(req.Text ?? "", req.Uuid, req.Images, ct).ConfigureAwait(false);
                    return new DaemonResponse { Id = req.Id };
                }

                case "steer":
                {
                    var runtime = RequireRuntime(req.Key);
                    await runtime.SteerAsync(req.Text ?? "", req.Images, req.Uuid ?? Guid.NewGuid().ToString(), ct).ConfigureAwait(false);
                    return new DaemonResponse { Id = req.Id };
                }

                case "respond":
                {
                    var runtime = RequireRuntime(req.Key);
                    var permReq = req.PermissionRequest ?? throw new InvalidOperationException("Missing permission request.");
                    var decision = req.PermissionDecision ?? throw new InvalidOperationException("Missing permission decision.");
                    await runtime.RespondAsync(permReq, decision, ct).ConfigureAwait(false);
                    return new DaemonResponse { Id = req.Id };
                }

                case "interrupt":
                {
                    var runtime = RequireRuntime(req.Key);
                    await runtime.InterruptAsync(ct).ConfigureAwait(false);
                    return new DaemonResponse { Id = req.Id };
                }

                case "set_model":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).SetModelAsync(req.Value ?? "", ct).ConfigureAwait(false) };

                case "set_permission_mode":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).SetPermissionModeAsync(req.Value ?? "", ct).ConfigureAwait(false) };

                case "set_effort":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).SetEffortAsync(req.Value, ct).ConfigureAwait(false) };

                case "set_fast_mode":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).SetFastModeAsync(req.Flag ?? false, ct).ConfigureAwait(false) };

                case "set_workflow_settings":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).SetWorkflowSettingsAsync(req.Flag, req.Size, ct).ConfigureAwait(false) };

                case "stop_task":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).StopTaskAsync(req.Value ?? "", ct).ConfigureAwait(false) };

                case "background_task":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).BackgroundTaskAsync(req.Value ?? "", ct).ConfigureAwait(false) };

                case "rename":
                    return new DaemonResponse { Id = req.Id, BoolResult = await RequireRuntime(req.Key).RenameAsync(req.Value ?? "", ct).ConfigureAwait(false) };

                case "generate_title":
                    return new DaemonResponse { Id = req.Id, StringResult = await RequireRuntime(req.Key).GenerateTitleAsync(req.Text ?? "", req.Flag ?? true, ct).ConfigureAwait(false) };

                case "set_remote_control":
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        RemoteControl = await RequireRuntime(req.Key).SetRemoteControlAsync(req.Flag ?? false, req.Text, req.Value, ct).ConfigureAwait(false),
                    };

                case "stop_session":
                {
                    if (req.Key is { } key && _host.Find(key) is { } runtime)
                    {
                        await runtime.StopAsync().ConfigureAwait(false);
                    }

                    return new DaemonResponse { Id = req.Id };
                }

                case "remove_session":
                {
                    if (req.Key is { } key)
                    {
                        UnsubscribeRuntime(key);
                        await _host.RemoveAsync(key).ConfigureAwait(false);
                    }

                    return new DaemonResponse { Id = req.Id };
                }

                case "get_hub_state":
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        HubState = _server.Hub?.GetState() ?? new DaemonHubState(),
                    };

                case "get_session_sync":
                    return new DaemonResponse
                    {
                        Id = req.Id,
                        SessionSync = _server.Hub?.GetSessionSyncStatus(req.Backend ?? "", req.Key ?? "")
                            ?? new DaemonSessionSyncInfo(0, ""),
                    };

                case "hub_reload":
                    if (_server.Hub is { } reloadHub)
                    {
                        await reloadHub.ReloadSettingsAsync().ConfigureAwait(false);
                    }

                    return new DaemonResponse
                    {
                        Id = req.Id,
                        HubState = _server.Hub?.GetState() ?? new DaemonHubState(),
                    };

                case "hub_sync_now":
                    _server.Hub?.WakeSync();
                    return new DaemonResponse { Id = req.Id };

                case "hub_delete_session":
                    if (_server.Hub is { } delHub && !string.IsNullOrWhiteSpace(req.Key))
                    {
                        await delHub.DeleteSessionAsync(req.Backend ?? "", req.Key).ConfigureAwait(false);
                    }

                    return new DaemonResponse { Id = req.Id };

                case "shutdown_daemon":
                {
                    _ = Task.Run(() => _server.RequestShutdown());
                    return new DaemonResponse { Id = req.Id };
                }

                default:
                    throw new InvalidOperationException($"Unknown daemon method: {req.Method}");
            }
        }

        private string RequireKey(string? key) =>
            string.IsNullOrWhiteSpace(key) ? throw new InvalidOperationException("Missing session key.") : key;

        private ISessionRuntime RequireRuntime(string? key) =>
            _host.Find(RequireKey(key)) ?? throw new InvalidOperationException($"Session '{key}' is not active in the daemon.");

        private void SubscribeRuntime(ISessionRuntime runtime)
        {
            if (_subscriptions.TryGetValue(runtime.Key, out var existing))
            {
                if (ReferenceEquals(existing.Runtime, runtime))
                {
                    return;
                }

                existing.Runtime.EnvelopedEventReceived -= existing.Handler;
                _subscriptions.TryRemove(runtime.Key, out _);
            }

            Action<SessionEventEnvelope> handler = env =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                if (DaemonEventCodec.ToWire(env) is { } wire)
                {
                    _ = WriteFrameAsync(new DaemonServerFrame { Kind = "event", Key = runtime.Key, Event = wire }, CancellationToken.None);
                }
            };

            runtime.EnvelopedEventReceived += handler;
            _subscriptions[runtime.Key] = (runtime, handler);
        }

        public void PostFrame(DaemonServerFrame frame)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = WriteFrameAsync(frame, CancellationToken.None);
            }
        }

        private void UnsubscribeRuntime(string key)
        {
            if (_subscriptions.TryRemove(key, out var sub))
            {
                sub.Runtime.EnvelopedEventReceived -= sub.Handler;
            }
        }

        private async Task WriteFrameAsync(DaemonServerFrame frame, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_pipe.IsConnected)
            {
                return;
            }

            try
            {
                var json = JsonSerializer.Serialize(frame, DaemonJsonContext.Default.DaemonServerFrame);
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) == 0 && _pipe.IsConnected)
                    {
                        await _writer.WriteLineAsync(json).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }
            catch (Exception)
            {
                // Pipe closed or serialization error; reader loop cleans up the connection.
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (var (_, sub) in _subscriptions)
            {
                sub.Runtime.EnvelopedEventReceived -= sub.Handler;
            }

            _subscriptions.Clear();

            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _writer.Dispose();
                _pipe.Dispose();
            }
            finally
            {
                _writeGate.Release();
                _writeGate.Dispose();
            }
        }
    }
}
