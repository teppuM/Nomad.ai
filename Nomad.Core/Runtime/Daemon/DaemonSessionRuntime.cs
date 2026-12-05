using Nomad.Core.Agents;
using Nomad.Core.Protocol;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Client-side proxy implementing <see cref="ISessionRuntime"/> over a <see cref="DaemonSessionHost"/>
/// named-pipe connection. Caches live state locally, buffers early pushed events during attach so no
/// live event is lost between <c>subscribe</c> and handler wiring, and never drops slightly reordered
/// live events.
/// </summary>
public sealed class DaemonSessionRuntime : ISessionRuntime
{
    private readonly DaemonSessionHost _host;
    private readonly Lock _stateLock = new();
    private readonly List<PermissionRequest> _pendingPermissions = [];
    private readonly List<SessionEventEnvelope> _earlyAttachBuffer = [];

    private bool _restartRequested;
    private bool _bufferingAttach;
    private string? _sessionId;
    private string? _workingDirectory;
    private string? _model;
    private string? _permissionMode;
    private bool _isProcessRunning;
    private bool _isTurnRunning;
    private bool _supportsSteering;
    private bool _canSteer;
    private long _processGeneration;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private long _contextTokens;
    private string? _pendingFolderMove;
    private long _replayedUpToSequence;
    private long _highestSequence;

    internal DaemonSessionRuntime(DaemonSessionHost host, string key, string backend, SessionSnapshot? initial = null)
    {
        _host = host;
        Key = key;
        Backend = AgentBackends.Normalize(backend);
        if (initial is not null)
        {
            ApplySnapshot(initial);
        }
    }

    public string Key { get; }

    public string Backend { get; }

    public string DisplayName => AgentBackends.Name(Backend);

    public string? SessionId { get { lock (_stateLock) return _sessionId; } }

    public string? WorkingDirectory { get { lock (_stateLock) return _workingDirectory; } }

    public string? Model { get { lock (_stateLock) return _model; } }

    public string? PermissionMode { get { lock (_stateLock) return _permissionMode; } }

    public bool IsProcessRunning { get { lock (_stateLock) return _isProcessRunning; } }

    public bool IsTurnRunning { get { lock (_stateLock) return _isTurnRunning; } }

    public bool SupportsSteering { get { lock (_stateLock) return _supportsSteering; } }

    public bool CanSteer { get { lock (_stateLock) return _canSteer; } }

    public long ProcessGeneration { get { lock (_stateLock) return _processGeneration; } }

    public DateTime LastActivityUtc { get { lock (_stateLock) return _lastActivityUtc; } }

    public long CurrentSequence { get { lock (_stateLock) return _highestSequence; } }

    public CancellationToken AgentToolsStopped => CancellationToken.None;

    public event Action<AgentEvent>? EventReceived;

    public event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    public void RequestRestart()
    {
        lock (_stateLock)
        {
            _restartRequested = true;
        }
    }

    public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(options, hasBackgroundWork: false, isForkSourceRunning: null, cancellationToken);

    public async Task<bool> EnsureStartedAsync(
        AgentStartOptions options,
        bool hasBackgroundWork = false,
        Func<string, bool>? isForkSourceRunning = null,
        CancellationToken cancellationToken = default)
    {
        bool forceRestart;
        lock (_stateLock)
        {
            forceRestart = _restartRequested;
            _restartRequested = false;
        }

        var response = await _host.SendAsync(new DaemonRequest
        {
            Method = "ensure_started",
            Key = Key,
            Backend = Backend,
            Options = options,
            HasBackgroundWork = hasBackgroundWork,
            ForceRestart = forceRestart,
        }, cancellationToken).ConfigureAwait(false);

        if (response.StartResult is not { } result)
        {
            throw new InvalidOperationException("Daemon returned an empty start result.");
        }

        ApplySnapshot(result.Snapshot.ToSnapshot());
        return result.StartedFresh;
    }

    /// <summary>
    /// Subscribes to live events for this session and returns the daemon's current snapshot with any
    /// buffered events after <paramref name="afterSequence"/>. Early live events that arrive during
    /// the subscribe round-trip are held until <see cref="CompleteAttach"/> is called after the
    /// caller has wired its event handlers, preventing any lost events or stale snapshot overwrites.
    /// </summary>
    public async Task<SessionSnapshot> SubscribeAsync(long afterSequence = 0, bool attachOnly = false, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _bufferingAttach = true;
            _earlyAttachBuffer.Clear();
        }

        try
        {
            var response = await _host.SendAsync(new DaemonRequest
            {
                Method = "subscribe",
                Key = Key,
                Backend = Backend,
                Flag = attachOnly ? true : null,
                AfterSequence = afterSequence,
            }, cancellationToken).ConfigureAwait(false);

            if (response.Snapshot is not { } payload)
            {
                throw new InvalidOperationException("Daemon returned an empty subscribe snapshot.");
            }

            var snapshot = payload.ToSnapshot();
            lock (_stateLock)
            {
                ApplySnapshotLocked(snapshot);
                _replayedUpToSequence = snapshot.CurrentSequence;
            }

            return snapshot;
        }
        catch
        {
            lock (_stateLock)
            {
                _bufferingAttach = false;
                _earlyAttachBuffer.Clear();
            }

            throw;
        }
    }

    /// <summary>
    /// Ends the attach buffering window and flushes any live events that arrived after the subscribe
    /// snapshot while the caller was wiring its event handlers.
    /// </summary>
    public void CompleteAttach()
    {
        List<SessionEventEnvelope> toFlush;
        lock (_stateLock)
        {
            _bufferingAttach = false;
            toFlush = _earlyAttachBuffer.Where(e => e.Sequence > _replayedUpToSequence).ToList();
            _earlyAttachBuffer.Clear();
            foreach (var env in toFlush)
            {
                ApplyEventStateLocked(env);
            }
        }

        foreach (var env in toFlush)
        {
            EventReceived?.Invoke(env.Event);
            EnvelopedEventReceived?.Invoke(env);
        }
    }

    public Task SendPromptAsync(string text, string? uuid = null, IReadOnlyList<PromptImage>? images = null, CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "send_prompt", Key = Key, Text = text, Uuid = uuid, Images = images }, cancellationToken);

    public Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "steer", Key = Key, Text = text, Uuid = uuid, Images = images }, cancellationToken);

    public async Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, request.RequestId, StringComparison.Ordinal));
        }

        await _host.SendAsync(new DaemonRequest
        {
            Method = "respond",
            Key = Key,
            PermissionRequest = request,
            PermissionDecision = decision,
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task InterruptAsync(CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "interrupt", Key = Key }, cancellationToken);

    public async Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_model", Key = Key, Value = model }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_permission_mode", Key = Key, Value = mode }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_effort", Key = Key, Value = effort }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_fast_mode", Key = Key, Flag = enabled }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_workflow_settings", Key = Key, Flag = ultracode, Size = size }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "stop_task", Key = Key, Value = taskId }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "background_task", Key = Key, Value = taskId }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "rename", Key = Key, Value = title }, cancellationToken).ConfigureAwait(false)).BoolResult == true;

    public async Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "generate_title", Key = Key, Text = description, Flag = persist }, cancellationToken).ConfigureAwait(false)).StringResult;

    public async Task<RemoteControlInfo?> SetRemoteControlAsync(bool enabled, string? name, string? reattachSessionId = null, CancellationToken cancellationToken = default) =>
        (await _host.SendAsync(new DaemonRequest { Method = "set_remote_control", Key = Key, Flag = enabled, Text = name, Value = reattachSessionId }, cancellationToken).ConfigureAwait(false)).RemoteControl;

    public async Task StopAsync()
    {
        lock (_stateLock)
        {
            _isProcessRunning = false;
            _isTurnRunning = false;
            _canSteer = false;
            _pendingPermissions.Clear();
            _pendingFolderMove = null;
        }

        await _host.SendAsync(new DaemonRequest { Method = "stop_session", Key = Key }, CancellationToken.None).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public SessionSnapshot GetSnapshot(long afterSequence = 0)
    {
        lock (_stateLock)
        {
            return new SessionSnapshot
            {
                Key = Key,
                Backend = Backend,
                SessionId = _sessionId,
                WorkingDirectory = _workingDirectory,
                Model = _model,
                PermissionMode = _permissionMode,
                IsProcessRunning = _isProcessRunning,
                IsTurnRunning = _isTurnRunning,
                SupportsSteering = _supportsSteering,
                CanSteer = _canSteer,
                ProcessGeneration = _processGeneration,
                LastActivityUtc = _lastActivityUtc,
                ContextTokens = _contextTokens,
                PendingFolderMove = _pendingFolderMove,
                PendingPermissions = _pendingPermissions.ToList(),
                CurrentSequence = _highestSequence,
                OldestBufferedSequence = _highestSequence,
            };
        }
    }

    internal void ApplySnapshot(SessionSnapshot s)
    {
        lock (_stateLock)
        {
            ApplySnapshotLocked(s);
        }
    }

    private void ApplySnapshotLocked(SessionSnapshot s)
    {
        _sessionId = s.SessionId ?? _sessionId;
        _workingDirectory = s.WorkingDirectory ?? _workingDirectory;
        _model = s.Model ?? _model;
        _permissionMode = s.PermissionMode ?? _permissionMode;
        _isProcessRunning = s.IsProcessRunning;
        _isTurnRunning = s.IsTurnRunning;
        _supportsSteering = s.SupportsSteering;
        _canSteer = s.CanSteer;
        _processGeneration = s.ProcessGeneration;
        _lastActivityUtc = s.LastActivityUtc;
        _contextTokens = s.ContextTokens;
        _pendingFolderMove = s.PendingFolderMove;
        _pendingPermissions.Clear();
        _pendingPermissions.AddRange(s.PendingPermissions);
        _highestSequence = s.CurrentSequence;
    }

    /// <summary>
    /// Called when the daemon stops or disconnects unexpectedly so attached view models cleanly
    /// detach and can start a fresh daemon session on the next prompt.
    /// </summary>
    internal void OnTransportDisconnected(bool expected)
    {
        SessionEventEnvelope? exitEnvelope = null;
        lock (_stateLock)
        {
            var wasRunning = _isProcessRunning;
            _isProcessRunning = false;
            _isTurnRunning = false;
            _canSteer = false;
            _pendingPermissions.Clear();
            _pendingFolderMove = null;
            _bufferingAttach = false;
            _earlyAttachBuffer.Clear();
            _replayedUpToSequence = 0;

            if (wasRunning)
            {
                _highestSequence++;
                var exit = new ProcessExitedEvent(0, expected, expected ? "" : "Connection to Nomad.Daemon was lost.");
                exitEnvelope = new SessionEventEnvelope(_highestSequence, _processGeneration, exit);
            }

            _processGeneration = 0;
            _highestSequence = 0;
        }

        if (exitEnvelope is { } env)
        {
            EventReceived?.Invoke(env.Event);
            EnvelopedEventReceived?.Invoke(env);
        }
    }

    internal void DeliverWireEvent(DaemonEventWire wire)
    {
        if (DaemonEventCodec.FromWire(wire) is not { } envelope)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_bufferingAttach)
            {
                _earlyAttachBuffer.Add(envelope);
                return;
            }

            if (envelope.Sequence <= _replayedUpToSequence)
            {
                return;
            }

            ApplyEventStateLocked(envelope);
        }

        EventReceived?.Invoke(envelope.Event);
        EnvelopedEventReceived?.Invoke(envelope);
    }

    private void ApplyEventStateLocked(SessionEventEnvelope envelope)
    {
        _highestSequence = Math.Max(_highestSequence, envelope.Sequence);
        _processGeneration = Math.Max(_processGeneration, envelope.ProcessGeneration);
        _lastActivityUtc = DateTime.UtcNow;

        switch (envelope.Event)
        {
            case SessionStartedEvent started:
                if (!string.IsNullOrEmpty(started.SessionId)) _sessionId = started.SessionId;
                if (!string.IsNullOrEmpty(started.WorkingDirectory)) _workingDirectory = started.WorkingDirectory;
                if (!string.IsNullOrEmpty(started.Model)) _model = started.Model;
                if (!string.IsNullOrEmpty(started.PermissionMode)) _permissionMode = started.PermissionMode;
                _isProcessRunning = true;
                break;
            case TurnStartedEvent or TurnResumedEvent or RemotePromptEvent:
                _isTurnRunning = true;
                _canSteer = _supportsSteering;
                break;
            case PermissionRequestedEvent p:
                _pendingPermissions.Add(p.Request);
                break;
            case PermissionCancelledEvent pc:
                _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, pc.RequestId, StringComparison.Ordinal));
                break;
            case FolderMoveApprovedEvent move:
                _pendingFolderMove = move.Path;
                break;
            case PermissionModeChangedEvent mode:
                _permissionMode = mode.Mode;
                break;
            case ModelChangedEvent model:
                _model = model.Model;
                break;
            case ContextUsageEvent usage:
                _contextTokens = usage.Tokens;
                break;
            case ContextCompactedEvent:
                _contextTokens = 0;
                break;
            case TurnCompletedEvent done:
                _isTurnRunning = false;
                _canSteer = false;
                _pendingPermissions.Clear();
                if (done.Result.ContextTokens > 0) _contextTokens = done.Result.ContextTokens;
                break;
            case ProcessExitedEvent:
                _isProcessRunning = false;
                _isTurnRunning = false;
                _canSteer = false;
                _pendingPermissions.Clear();
                _pendingFolderMove = null;
                break;
        }
    }
}
