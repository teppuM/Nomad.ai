using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime;

/// <summary>
/// Headless in-process runtime for one live agent session. Owns the underlying <see cref="IAgentBackend"/>
/// process lifecycle, tracks attachable live state, and buffers numbered events for mid-turn catch-up.
/// </summary>
public sealed class SessionRuntime : ISessionRuntime
{
    private const int MaxBufferedEvents = 10_000;

    private readonly Func<string, IAgentBackend> _backendFactory;
    private readonly SessionStore? _store;
    private readonly string? _rawLogPath;
    private readonly Lock _stateLock = new();
    private readonly Lock _rawLogLock = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);

    private readonly List<SessionEventEnvelope> _buffer = [];
    private readonly List<PermissionRequest> _pendingPermissions = [];
    private readonly List<SessionQueueItem> _queue = [];

    private IAgentBackend? _inner;
    private CancellationTokenSource _agentToolsStop = new();
    private bool _restartRequired;
    private bool _disposed;
    private long _stopGeneration;
    private (string? Path, DateTime Written) _startedPrompt;

    private string? _sessionId;
    private string? _workingDirectory;
    private string? _model;
    private string? _effort;
    private string? _permissionMode;
    private bool _fastMode;
    private bool _ultracode;
    private bool _remoteControl;
    private string? _remoteControlStatus;
    private bool _isTurnRunning;
    private bool _sendInFlight;
    private long _processGeneration;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private long _contextTokens;
    private string? _pendingFolderMove;
    private long _sequence;

    public SessionRuntime(
        string key,
        string backend,
        Func<string, IAgentBackend>? backendFactory = null,
        SessionStore? store = null,
        string? rawLogPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
        Backend = AgentBackends.Normalize(backend);
        _backendFactory = backendFactory ?? AgentBackends.Create;
        _store = store;
        _rawLogPath = rawLogPath;
    }

    public string Key { get; }

    public string Backend { get; }

    /// <summary>Headless transcript projection for phone/browser serving without Avalonia.</summary>
    public SessionTranscript Transcript { get; } = new();

    /// <summary>
    /// When true, queued prompts added via <see cref="EnqueuePrompt"/> are sent automatically when a
    /// running turn finishes normally. Enabled by <c>Nomad.Daemon</c> when running headless.
    /// </summary>
    public bool AutoDrainQueueWhenIdle { get; set; }

    public string DisplayName
    {
        get
        {
            lock (_stateLock)
            {
                return _inner?.DisplayName ?? AgentBackends.Name(Backend);
            }
        }
    }

    public string? SessionId
    {
        get
        {
            lock (_stateLock)
            {
                return _sessionId ?? _inner?.SessionId;
            }
        }
    }

    public string? WorkingDirectory
    {
        get
        {
            lock (_stateLock)
            {
                return _workingDirectory;
            }
        }
    }

    public string? Model
    {
        get
        {
            lock (_stateLock)
            {
                return _model;
            }
        }
    }

    public string? PermissionMode
    {
        get
        {
            lock (_stateLock)
            {
                return _permissionMode;
            }
        }
    }

    public bool IsProcessRunning
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner?.IsProcessRunning == true;
        }
    }

    public bool IsTurnRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _isTurnRunning;
            }
        }
    }

    public bool SupportsSteering
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner is ISteerableBackend;
        }
    }

    public bool CanSteer
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner is ISteerableBackend { CanSteer: true };
        }
    }

    public long ProcessGeneration
    {
        get
        {
            lock (_stateLock)
            {
                return _processGeneration;
            }
        }
    }

    public DateTime LastActivityUtc
    {
        get
        {
            lock (_stateLock)
            {
                return _lastActivityUtc;
            }
        }
    }

    public long CurrentSequence
    {
        get
        {
            lock (_stateLock)
            {
                return _sequence;
            }
        }
    }

    public CancellationToken AgentToolsStopped
    {
        get
        {
            lock (_stateLock)
            {
                return _agentToolsStop.Token;
            }
        }
    }

    public event Action<AgentEvent>? EventReceived;

    public event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    public void RequestRestart()
    {
        lock (_stateLock)
        {
            _restartRequired = true;
        }
    }

    /// <summary>
    /// Lazily loads disk history into <see cref="Transcript"/> if it has not been populated yet.
    /// Safe to call from headless phone/browser serving paths.
    /// </summary>
    public bool TryHydrateTranscript(string? explicitSessionId = null)
    {
        if (Transcript.IsHistoryLoaded || _store is null)
        {
            return false;
        }

        var id = explicitSessionId ?? SessionId;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        try
        {
            var file = _store.FindTranscript(id);
            if (file is null || !File.Exists(file))
            {
                return false;
            }

            var history = SessionStore.LoadHistory(file);
            return Transcript.LoadHistoryIfUnloaded(history);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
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
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var promptStamp = PromptStamp(options.SystemPromptFile);
            IAgentBackend? oldBackend = null;
            long stopGeneration;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }

                stopGeneration = _stopGeneration;

                // The folder's system prompt changed (edited, or another file chosen) since the process started:
                // the process holds the old one for good, so it restarts on the same conversation. Not while
                // background work would die with it.
                if (Backend is AgentBackends.ClaudeCode or AgentBackends.Codex
                    && _inner is { IsProcessRunning: true }
                    && !_restartRequired
                    && !hasBackgroundWork
                    && promptStamp != _startedPrompt)
                {
                    _restartRequired = true;
                }

                if (_inner is { IsProcessRunning: true } && !_restartRequired)
                {
                    return false;
                }

                oldBackend = _inner;
                _inner = null;
                _restartRequired = false;
            }

            if (oldBackend is not null)
            {
                await oldBackend.DisposeAsync().ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_disposed || _stopGeneration != stopGeneration)
                {
                    return false;
                }
            }

            var backend = _backendFactory(Backend);
            if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
            {
                TryHydrateTranscript(options.ResumeSessionId);
            }
            else
            {
                Transcript.MarkHistoryLoaded();
            }

            if (_rawLogPath is { } log && backend is ClaudeCodeBackend claude)
            {
                claude.RawLine += (line, outgoing) =>
                {
                    lock (_rawLogLock)
                    {
                        File.AppendAllText(log, (outgoing ? "> " : "< ") + line + Environment.NewLine);
                    }
                };
            }

            backend.EventReceived += e => OnInnerEvent(backend, e);

            lock (_stateLock)
            {
                if (_disposed || _stopGeneration != stopGeneration)
                {
                    _ = backend.DisposeAsync();
                    return false;
                }

                // StartAsync can announce the session before its await completes (Codex and OpenCode do).
                // OnInnerEvent accepts only this backend's events, so register it before it can send any.
                _inner = backend;
                _startedPrompt = promptStamp;
                _workingDirectory = options.WorkingDirectory;
                _model = options.Model ?? _model;
                _effort = options.Effort ?? _effort;
                _permissionMode = options.PermissionMode ?? _permissionMode;
                _fastMode = options.FastMode;
                _ultracode = options.Ultracode;
                if (!options.ForkSession && !string.IsNullOrEmpty(options.ResumeSessionId))
                {
                    _sessionId ??= options.ResumeSessionId;
                }

                _processGeneration++;
                _lastActivityUtc = DateTime.UtcNow;
            }

            try
            {
                // Claude Code resumes a session with the system prompt it saved when the session started, not the file it is
                // given and not what Nomad appends: when either is no longer the saved one, drop the saved copy so both apply.
                // A fork resumes from the chat it came from, so that chat's saved copy counts, unless that chat is running now
                // (its file is being written).
                var from = options.ResumeSessionId;
                var forkRunning = options.ForkSession && from is not null && (isForkSourceRunning?.Invoke(from) ?? false);
                if (backend is ClaudeCodeBackend && from is { } id && !forkRunning && _store?.FindTranscript(id) is { } transcript)
                {
                    var promptFile = promptStamp.Path;
                    await Task.Run(() =>
                    {
                        try
                        {
                            PromptSnapshots.DropIfStale(
                                transcript,
                                promptFile is null ? null : File.ReadAllText(promptFile),
                                ClaudeCodeBackend.AppendedSystemPrompt(options.SuggestNewChats));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Left as it is: the session keeps the prompt it has.
                        }
                    }, cancellationToken).ConfigureAwait(false);
                }

                await backend.StartAsync(options, cancellationToken).ConfigureAwait(false);

                bool stoppedDuringStart;
                lock (_stateLock)
                {
                    stoppedDuringStart = _disposed || _stopGeneration != stopGeneration || !ReferenceEquals(_inner, backend);
                    if (stoppedDuringStart && ReferenceEquals(_inner, backend))
                    {
                        _inner = null;
                    }
                }

                if (stoppedDuringStart)
                {
                    await backend.DisposeAsync().ConfigureAwait(false);
                    return false;
                }

                return true;
            }
            catch
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_inner, backend))
                    {
                        _inner = null;
                        _isTurnRunning = false;
                        _pendingPermissions.Clear();
                        _pendingFolderMove = null;
                    }
                }

                await backend.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// Atomically queues <paramref name="text"/> if a turn is running, or sends it immediately if idle.
    /// Returns true if queued behind a running turn, false if sent immediately.
    /// </summary>
    public async Task<bool> EnqueueOrSendAsync(
        string text,
        IReadOnlyList<PromptImage>? images = null,
        string? from = null,
        CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_isTurnRunning || _sendInFlight)
            {
                _queue.Add(new SessionQueueItem(Guid.NewGuid().ToString("N"), text, images, from));
                return true;
            }

            _sendInFlight = true;
        }

        try
        {
            await SendPromptCoreAsync(text, null, images, from, broadcastPrompt: true, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_stateLock)
            {
                _sendInFlight = false;
            }
        }
    }

    public SessionQueueItem EnqueuePrompt(string text, IReadOnlyList<PromptImage>? images = null, string? from = null)
    {
        var item = new SessionQueueItem(Guid.NewGuid().ToString("N"), text, images, from);
        lock (_stateLock)
        {
            _queue.Add(item);
        }

        return item;
    }

    public bool RemoveQueuedPrompt(string id)
    {
        lock (_stateLock)
        {
            return _queue.RemoveAll(q => string.Equals(q.Id, id, StringComparison.Ordinal)) > 0;
        }
    }

    public bool EditQueuedPrompt(string id, string text)
    {
        lock (_stateLock)
        {
            var idx = _queue.FindIndex(q => string.Equals(q.Id, id, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            _queue[idx] = _queue[idx] with { Text = text };
            return true;
        }
    }

    public IReadOnlyList<SessionQueueItem> GetQueuedPrompts()
    {
        lock (_stateLock)
        {
            return _queue.ToList();
        }
    }

    public Task SendPromptAsync(
        string text,
        string? uuid = null,
        IReadOnlyList<PromptImage>? images = null,
        CancellationToken cancellationToken = default) =>
        SendPromptCoreAsync(text, uuid, images, from: null, broadcastPrompt: false, cancellationToken);

    private async Task SendPromptCoreAsync(
        string text,
        string? uuid,
        IReadOnlyList<PromptImage>? images,
        string? from,
        bool broadcastPrompt,
        CancellationToken cancellationToken)
    {
        var backend = RequireInner();
        var effectiveUuid = uuid ?? (broadcastPrompt ? Guid.NewGuid().ToString("D") : null);
        Transcript.RecordUserPrompt(text, from);
        var setTurnRunning = false;
        if (broadcastPrompt)
        {
            setTurnRunning = PublishExternalPrompt(text, effectiveUuid);
        }

        try
        {
            await backend.SendPromptAsync(text, effectiveUuid, images, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (setTurnRunning)
            {
                lock (_stateLock)
                {
                    if (_inner is null || !_inner.IsTurnRunning)
                    {
                        _isTurnRunning = false;
                    }
                }
            }

            throw;
        }
    }

    private bool PublishExternalPrompt(string text, string? uuid)
    {
        var remoteEvent = new RemotePromptEvent(text, uuid);
        SessionEventEnvelope envelope;
        bool flippedToRunning;
        lock (_stateLock)
        {
            flippedToRunning = !_isTurnRunning;
            if (flippedToRunning)
            {
                _buffer.Clear();
            }

            _isTurnRunning = true;
            _lastActivityUtc = DateTime.UtcNow;
            _sequence++;
            envelope = new SessionEventEnvelope(_sequence, _processGeneration, remoteEvent);
            _buffer.Add(envelope);
            if (_buffer.Count > MaxBufferedEvents)
            {
                _buffer.RemoveRange(0, _buffer.Count - MaxBufferedEvents);
            }
        }

        // Only notify enveloped subscribers (daemon pipe / desktop): Transcript.RecordUserPrompt already
        // recorded this prompt, and RelayPublisher listens to EventReceived and relays TurnStartedEvent.
        EnvelopedEventReceived?.Invoke(envelope);
        return flippedToRunning;
    }

    public Task SteerAsync(
        string text,
        IReadOnlyList<PromptImage>? images,
        string uuid,
        CancellationToken cancellationToken = default)
    {
        if (GetInner() is not ISteerableBackend steerable)
        {
            throw new InvalidOperationException($"{DisplayName} does not support steering a running turn.");
        }

        Transcript.RecordUserPrompt(text);
        return steerable.SteerAsync(text, images, uuid, cancellationToken);
    }

    public async Task RespondAsync(
        PermissionRequest request,
        PermissionDecision decision,
        CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, request.RequestId, StringComparison.Ordinal));
        }

        var answerLabel = decision.Choice switch
        {
            PermissionChoice.AllowForSession => "Allowed for session",
            PermissionChoice.Allow => decision.UpdatedInput is not null ? "Answered" : "Allowed",
            _ => "Denied",
        };
        Transcript.MarkPermissionAnswered(request.RequestId, answerLabel);

        if (GetInner() is { } backend)
        {
            await backend.RespondAsync(request, decision, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        CancelAgentTools();
        return GetInner() is { } backend ? backend.InterruptAsync(cancellationToken) : Task.CompletedTask;
    }

    public async Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return false;
        }

        var ok = await backend.SetModelAsync(model, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _model = model;
            }
        }

        return ok;
    }

    public async Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return false;
        }

        var ok = await backend.SetPermissionModeAsync(mode, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _permissionMode = mode;
            }
        }

        return ok;
    }

    public async Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return false;
        }

        var ok = await backend.SetEffortAsync(effort, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _effort = effort;
            }
        }

        return ok;
    }

    public async Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return false;
        }

        var ok = await backend.SetFastModeAsync(enabled, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _fastMode = enabled;
            }
        }

        return ok;
    }

    public async Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return false;
        }

        var ok = await backend.SetWorkflowSettingsAsync(ultracode, size, cancellationToken).ConfigureAwait(false);
        if (ok && ultracode.HasValue)
        {
            lock (_stateLock)
            {
                _ultracode = ultracode.Value;
            }
        }

        return ok;
    }

    public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.StopTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.BackgroundTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.RenameAsync(title, cancellationToken)
            : Task.FromResult(false);

    public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
        GetInner() is { } backend
            ? backend.GenerateTitleAsync(description, persist, cancellationToken)
            : Task.FromResult<string?>(null);

    public async Task<RemoteControlInfo?> SetRemoteControlAsync(
        bool enabled,
        string? name,
        string? reattachSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend)
        {
            return null;
        }

        var info = await backend.SetRemoteControlAsync(enabled, name, reattachSessionId, cancellationToken).ConfigureAwait(false);
        lock (_stateLock)
        {
            _remoteControl = enabled && info is not null;
            _remoteControlStatus = _remoteControl ? info?.SessionUrl ?? "On" : null;
        }

        return info;
    }

    public async Task StopAsync()
    {
        CancelAgentTools();
        IAgentBackend? backend;
        lock (_stateLock)
        {
            _stopGeneration++;
            backend = _inner;
            _inner = null;
            _restartRequired = false;
            _isTurnRunning = false;
            _sendInFlight = false;
            _remoteControl = false;
            _remoteControlStatus = null;
            _pendingPermissions.Clear();
            _queue.Clear();
            _pendingFolderMove = null;
            _buffer.Clear();
        }

        if (backend is not null)
        {
            await backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopGeneration++;
        }

        await StopAsync().ConfigureAwait(false);

        // Wait for any in-flight EnsureStartedAsync to exit before disposing the semaphore.
        await _startGate.WaitAsync().ConfigureAwait(false);
        _startGate.Release();
        _startGate.Dispose();
    }

    public SessionSnapshot GetSnapshot(long afterSequence = 0)
    {
        lock (_stateLock)
        {
            var inner = _inner;
            var oldest = _buffer.Count > 0 ? _buffer[0].Sequence : _sequence;
            var truncated = afterSequence > 0 && afterSequence < _sequence
                && (_buffer.Count == 0 || afterSequence < _buffer[0].Sequence - 1);
            var buffered = afterSequence <= 0
                ? _buffer.ToList()
                : _buffer.Where(e => e.Sequence > afterSequence).ToList();

            return new SessionSnapshot
            {
                Key = Key,
                Backend = Backend,
                SessionId = _sessionId ?? inner?.SessionId,
                WorkingDirectory = _workingDirectory,
                Model = _model,
                Effort = _effort,
                PermissionMode = _permissionMode,
                FastMode = _fastMode,
                Ultracode = _ultracode,
                RemoteControl = _remoteControl,
                RemoteControlStatus = _remoteControlStatus,
                IsProcessRunning = inner?.IsProcessRunning == true,
                IsTurnRunning = _isTurnRunning,
                SupportsSteering = inner is ISteerableBackend,
                CanSteer = inner is ISteerableBackend { CanSteer: true },
                ProcessGeneration = _processGeneration,
                LastActivityUtc = _lastActivityUtc,
                ContextTokens = _contextTokens,
                PendingFolderMove = _pendingFolderMove,
                PendingPermissions = _pendingPermissions.ToList(),
                QueuedPrompts = _queue.ToList(),
                CurrentSequence = _sequence,
                OldestBufferedSequence = oldest,
                BufferTruncated = truncated,
                BufferedEvents = buffered,
            };
        }
    }

    private void CancelAgentTools()
    {
        CancellationTokenSource old;
        lock (_stateLock)
        {
            old = _agentToolsStop;
            _agentToolsStop = new CancellationTokenSource();
        }

        try
        {
            old.Cancel();
        }
        finally
        {
            old.Dispose();
        }
    }

    private IAgentBackend? GetInner()
    {
        lock (_stateLock)
        {
            return _inner;
        }
    }

    private IAgentBackend RequireInner() =>
        GetInner() ?? throw new InvalidOperationException($"{DisplayName} is not running.");

    private void OnInnerEvent(IAgentBackend source, AgentEvent e)
    {
        SessionEventEnvelope envelope;
        SessionQueueItem? nextQueued = null;
        IAgentBackend? exitedBackend = null;

        lock (_stateLock)
        {
            if (!ReferenceEquals(source, _inner))
            {
                return;
            }

            _lastActivityUtc = DateTime.UtcNow;

            switch (e)
            {
                case SessionStartedEvent started:
                    if (!string.IsNullOrEmpty(started.SessionId))
                    {
                        _sessionId = started.SessionId;
                    }

                    if (!string.IsNullOrEmpty(started.WorkingDirectory))
                    {
                        _workingDirectory = started.WorkingDirectory;
                    }

                    if (!string.IsNullOrEmpty(started.Model))
                    {
                        _model = started.Model;
                    }

                    if (!string.IsNullOrEmpty(started.PermissionMode))
                    {
                        _permissionMode = started.PermissionMode;
                    }

                    break;

                case TurnStartedEvent or TurnResumedEvent or RemotePromptEvent:
                    if (!_isTurnRunning)
                    {
                        _buffer.Clear();
                    }

                    _isTurnRunning = true;
                    break;

                case PermissionRequestedEvent requested:
                    _pendingPermissions.Add(requested.Request);
                    break;

                case PermissionCancelledEvent cancelled:
                    _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, cancelled.RequestId, StringComparison.Ordinal));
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

                case TurnCompletedEvent completed:
                    _isTurnRunning = false;
                    _sendInFlight = false;
                    _pendingPermissions.Clear();
                    if (completed.Result.ContextTokens > 0)
                    {
                        _contextTokens = completed.Result.ContextTokens;
                    }

                    if (completed.Result.Interrupted || completed.Result.IsError)
                    {
                        _queue.Clear();
                    }
                    else if (AutoDrainQueueWhenIdle && _queue.Count > 0)
                    {
                        nextQueued = _queue[0];
                        _queue.RemoveAt(0);
                    }

                    break;

                case ProcessExitedEvent:
                    _isTurnRunning = false;
                    _sendInFlight = false;
                    _remoteControl = false;
                    _remoteControlStatus = null;
                    _pendingPermissions.Clear();
                    _queue.Clear();
                    _pendingFolderMove = null;
                    exitedBackend = _inner;
                    _inner = null;
                    _buffer.Clear();
                    break;
            }

            _sequence++;
            envelope = new SessionEventEnvelope(_sequence, _processGeneration, e);
            _buffer.Add(envelope);
            if (_buffer.Count > MaxBufferedEvents)
            {
                _buffer.RemoveRange(0, _buffer.Count - MaxBufferedEvents);
            }
        }

        Transcript.Apply(e);
        EventReceived?.Invoke(e);
        EnvelopedEventReceived?.Invoke(envelope);

        if (exitedBackend is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await exitedBackend.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            });
        }

        if (nextQueued is { } queued)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await SendPromptCoreAsync(queued.Text, null, queued.Images, queued.From, broadcastPrompt: true, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Transcript.RecordNotice("Could not deliver queued message: " + ex.Message);
                }
            });
        }
    }

    private static (string? Path, DateTime Written) PromptStamp(string? path)
    {
        try
        {
            return (path, path is null ? default : File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (path, default);
        }
    }
}
