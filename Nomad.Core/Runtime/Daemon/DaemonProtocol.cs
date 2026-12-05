using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nomad.Core.Agents;
using Nomad.Core.Hub;
using Nomad.Core.Protocol;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Wire protocol constants, messages, and NativeAOT-safe JSON serialization for local
/// communication between <c>Nomad.App</c> and <c>Nomad.Daemon</c>.
/// </summary>
public static class DaemonProtocol
{
    public const int ProtocolVersion = 1;

    /// <summary>
    /// Per-user default pipe name so multiple Windows accounts never collide on the same pipe.
    /// </summary>
    public static string DefaultPipeName()
    {
        var identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12].ToLowerInvariant();
        return $"nomad-daemon-v{ProtocolVersion}-{hash}";
    }
}

public sealed record DaemonRequest
{
    public long Id { get; init; }
    public required string Method { get; init; }
    public string? Key { get; init; }
    public string? Backend { get; init; }
    public AgentStartOptions? Options { get; init; }
    public bool HasBackgroundWork { get; init; }
    public bool ForceRestart { get; init; }
    public string? Text { get; init; }
    public string? Uuid { get; init; }
    public IReadOnlyList<PromptImage>? Images { get; init; }
    public PermissionRequest? PermissionRequest { get; init; }
    public PermissionDecision? PermissionDecision { get; init; }
    public string? Value { get; init; }
    public bool? Flag { get; init; }
    public string? Size { get; init; }
    public long AfterSequence { get; init; }
}

public sealed record DaemonResponse
{
    public long Id { get; init; }
    public bool Ok { get; init; } = true;
    public string? Error { get; init; }
    public bool? BoolResult { get; init; }
    public string? StringResult { get; init; }
    public DaemonHelloPayload? Hello { get; init; }
    public DaemonStartResult? StartResult { get; init; }
    public DaemonSnapshotPayload? Snapshot { get; init; }
    public List<DaemonSessionSummary>? Sessions { get; init; }
    public RemoteControlInfo? RemoteControl { get; init; }
    public DaemonHubState? HubState { get; init; }
    public DaemonSessionSyncInfo? SessionSync { get; init; }
}

public sealed record DaemonHubState
{
    public bool IsEnrolled { get; init; }
    public bool IsConnected { get; init; }
    public string? Status { get; init; }
    public bool IsSyncing { get; init; }
    public double SyncFraction { get; init; }
    public int SyncTotal { get; init; }
    public string SyncPhaseText { get; init; } = "";
    public string SyncToolTip { get; init; } = "Syncing with Nomad Hub…";
    public bool HubRelays { get; init; }
    public bool HubAsked { get; init; }
    public bool StreamLive { get; init; }
    public bool ShowThinking { get; init; }
    public long SettingsGeneration { get; init; }
    public List<string> PinnedSessions { get; init; } = [];
    public List<string> ArchivedSessions { get; init; } = [];
    public Dictionary<string, string> RemoteHosts { get; init; } = [];
}

public sealed record DaemonSessionSyncInfo(int Status, string Detail);

public sealed record DaemonNotifyPayload(string Key, string? SessionId, string Title, string Message);

public sealed record DaemonShowFilePayload(string Key, string? SessionId, string Path, string? Caption);

public sealed record DaemonSessionActivityPayload(
    string Key,
    string Backend,
    string? SessionId,
    string? WorkingDirectory,
    bool IsProcessRunning,
    bool IsTurnRunning,
    DateTime LastActivityUtc);

public sealed record DaemonHelloPayload(int ProtocolVersion, string DaemonVersion, int ProcessId);

public sealed record DaemonStartResult(bool StartedFresh, long ProcessGeneration, DaemonSnapshotPayload Snapshot);

public sealed record DaemonSessionSummary
{
    public required string Key { get; init; }
    public required string Backend { get; init; }
    public string? SessionId { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? Model { get; init; }
    public string? PermissionMode { get; init; }
    public bool IsProcessRunning { get; init; }
    public bool IsTurnRunning { get; init; }
    public bool SupportsSteering { get; init; }
    public bool CanSteer { get; init; }
    public long ProcessGeneration { get; init; }
    public DateTime LastActivityUtc { get; init; }
    public long ContextTokens { get; init; }
    public string? PendingFolderMove { get; init; }
    public List<PermissionRequest> PendingPermissions { get; init; } = [];
    public List<SessionQueueItem> QueuedPrompts { get; init; } = [];
    public long CurrentSequence { get; init; }

    public static DaemonSessionSummary FromSnapshot(SessionSnapshot s) => new()
    {
        Key = s.Key,
        Backend = s.Backend,
        SessionId = s.SessionId,
        WorkingDirectory = s.WorkingDirectory,
        Model = s.Model,
        PermissionMode = s.PermissionMode,
        IsProcessRunning = s.IsProcessRunning,
        IsTurnRunning = s.IsTurnRunning,
        SupportsSteering = s.SupportsSteering,
        CanSteer = s.CanSteer,
        ProcessGeneration = s.ProcessGeneration,
        LastActivityUtc = s.LastActivityUtc,
        ContextTokens = s.ContextTokens,
        PendingFolderMove = s.PendingFolderMove,
        PendingPermissions = [.. s.PendingPermissions],
        QueuedPrompts = [.. s.QueuedPrompts],
        CurrentSequence = s.CurrentSequence,
    };

    public SessionSnapshot ToSnapshot(
        long oldestBufferedSequence = 0,
        bool bufferTruncated = false,
        IReadOnlyList<SessionEventEnvelope>? bufferedEvents = null) => new()
        {
            Key = Key,
            Backend = Backend,
            SessionId = SessionId,
            WorkingDirectory = WorkingDirectory,
            Model = Model,
            PermissionMode = PermissionMode,
            IsProcessRunning = IsProcessRunning,
            IsTurnRunning = IsTurnRunning,
            SupportsSteering = SupportsSteering,
            CanSteer = CanSteer,
            ProcessGeneration = ProcessGeneration,
            LastActivityUtc = LastActivityUtc,
            ContextTokens = ContextTokens,
            PendingFolderMove = PendingFolderMove,
            PendingPermissions = PendingPermissions,
            QueuedPrompts = QueuedPrompts,
            CurrentSequence = CurrentSequence,
            OldestBufferedSequence = oldestBufferedSequence > 0 ? oldestBufferedSequence : CurrentSequence,
            BufferTruncated = bufferTruncated,
            BufferedEvents = bufferedEvents ?? [],
        };
}

public sealed record DaemonSnapshotPayload
{
    public required DaemonSessionSummary Summary { get; init; }
    public long OldestBufferedSequence { get; init; }
    public bool BufferTruncated { get; init; }
    public List<DaemonEventWire> BufferedEvents { get; init; } = [];

    public static DaemonSnapshotPayload FromSnapshot(SessionSnapshot s)
    {
        var events = new List<DaemonEventWire>(s.BufferedEvents.Count);
        foreach (var env in s.BufferedEvents)
        {
            if (DaemonEventCodec.ToWire(env) is { } wire)
            {
                events.Add(wire);
            }
        }

        return new DaemonSnapshotPayload
        {
            Summary = DaemonSessionSummary.FromSnapshot(s),
            OldestBufferedSequence = s.OldestBufferedSequence,
            BufferTruncated = s.BufferTruncated,
            BufferedEvents = events,
        };
    }

    public SessionSnapshot ToSnapshot()
    {
        var events = new List<SessionEventEnvelope>(BufferedEvents.Count);
        foreach (var wire in BufferedEvents)
        {
            if (DaemonEventCodec.FromWire(wire) is { } env)
            {
                events.Add(env);
            }
        }

        return Summary.ToSnapshot(OldestBufferedSequence, BufferTruncated, events);
    }
}

public sealed record DaemonEventWire(long Sequence, long ProcessGeneration, string EventType, JsonElement EventData);

/// <summary>
/// Single line written from server to client: a response to a request (<c>Kind == "response"</c>),
/// a pushed session event (<c>Kind == "event"</c>), or a pushed Hub state update (<c>Kind == "hub_state"</c>).
/// </summary>
public sealed record DaemonServerFrame
{
    public required string Kind { get; init; }
    public DaemonResponse? Response { get; init; }
    public string? Key { get; init; }
    public DaemonEventWire? Event { get; init; }
    public DaemonHubState? HubState { get; init; }
    public string? SyncedSessionId { get; init; }
    public DaemonNotifyPayload? Notify { get; init; }
    public DaemonShowFilePayload? ShowFile { get; init; }
    public DaemonSessionActivityPayload? SessionActivity { get; init; }
}

/// <summary>
/// Encodes and decodes all <see cref="AgentEvent"/> subtypes without reflection.
/// </summary>
public static class DaemonEventCodec
{
    private static readonly Dictionary<Type, JsonTypeInfo> ByType = new();
    private static readonly Dictionary<string, JsonTypeInfo> ByName = new(StringComparer.Ordinal);

    static DaemonEventCodec()
    {
        var c = DaemonJsonContext.Default;
        foreach (var info in new JsonTypeInfo[]
        {
            c.SessionStartedEvent, c.AccountInfoEvent, c.TurnStartedEvent, c.TurnResumedEvent,
            c.RemotePromptEvent, c.PromptTakenEvent, c.TaskNotificationEvent, c.ForegroundTaskEndedEvent,
            c.SubagentStateEvent, c.TaskStartedEvent, c.WorkflowStartedEvent, c.WorkflowProgressEvent,
            c.WorkflowSettingsEvent, c.TaskUpdatedEvent, c.RemoteControlStateEvent, c.CommandOutputEvent,
            c.PromptSuggestionEvent, c.AssistantMessageStartedEvent, c.BlockStartedEvent, c.TextDeltaEvent,
            c.ThinkingDeltaEvent, c.BlockCompletedEvent, c.ToolCallEvent, c.ToolResultEvent,
            c.PermissionRequestedEvent, c.PermissionCancelledEvent, c.FolderMoveApprovedEvent,
            c.PermissionModeChangedEvent, c.ModelChangedEvent, c.StatusEvent, c.HookContextEvent,
            c.ContextUsageEvent, c.ContextCompactedEvent, c.TurnCompletedEvent, c.AgentErrorEvent,
            c.ProcessExitedEvent, c.RelayAnsweredEvent, c.RelayContextEvent, c.RelayPromptEvent,
        })
        {
            ByType[info.Type] = info;
            ByName[info.Type.Name] = info;
        }
    }

    public static DaemonEventWire? ToWire(SessionEventEnvelope envelope)
    {
        if (!ByType.TryGetValue(envelope.Event.GetType(), out var info))
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(envelope.Event, info);
        return new DaemonEventWire(envelope.Sequence, envelope.ProcessGeneration, info.Type.Name, element);
    }

    public static SessionEventEnvelope? FromWire(DaemonEventWire wire)
    {
        if (!ByName.TryGetValue(wire.EventType, out var info))
        {
            return null;
        }

        try
        {
            return wire.EventData.Deserialize(info) is AgentEvent e
                ? new SessionEventEnvelope(wire.Sequence, wire.ProcessGeneration, e)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = [typeof(OptionalJsonElementConverter)])]
[JsonSerializable(typeof(DaemonRequest))]
[JsonSerializable(typeof(DaemonResponse))]
[JsonSerializable(typeof(DaemonServerFrame))]
[JsonSerializable(typeof(DaemonHelloPayload))]
[JsonSerializable(typeof(DaemonStartResult))]
[JsonSerializable(typeof(DaemonSessionSummary))]
[JsonSerializable(typeof(DaemonSnapshotPayload))]
[JsonSerializable(typeof(DaemonHubState))]
[JsonSerializable(typeof(DaemonSessionSyncInfo))]
[JsonSerializable(typeof(DaemonNotifyPayload))]
[JsonSerializable(typeof(DaemonShowFilePayload))]
[JsonSerializable(typeof(DaemonSessionActivityPayload))]
[JsonSerializable(typeof(DaemonEventWire))]
[JsonSerializable(typeof(AgentStartOptions))]
[JsonSerializable(typeof(PromptImage))]
[JsonSerializable(typeof(PermissionRequest))]
[JsonSerializable(typeof(PermissionDecision))]
[JsonSerializable(typeof(SessionQueueItem))]
[JsonSerializable(typeof(RemoteControlInfo))]
[JsonSerializable(typeof(SessionStartedEvent))]
[JsonSerializable(typeof(AccountInfoEvent))]
[JsonSerializable(typeof(TurnStartedEvent))]
[JsonSerializable(typeof(TurnResumedEvent))]
[JsonSerializable(typeof(RemotePromptEvent))]
[JsonSerializable(typeof(PromptTakenEvent))]
[JsonSerializable(typeof(TaskNotificationEvent))]
[JsonSerializable(typeof(ForegroundTaskEndedEvent))]
[JsonSerializable(typeof(SubagentStateEvent))]
[JsonSerializable(typeof(TaskStartedEvent))]
[JsonSerializable(typeof(WorkflowStartedEvent))]
[JsonSerializable(typeof(WorkflowProgressEvent))]
[JsonSerializable(typeof(WorkflowSettingsEvent))]
[JsonSerializable(typeof(TaskUpdatedEvent))]
[JsonSerializable(typeof(RemoteControlStateEvent))]
[JsonSerializable(typeof(CommandOutputEvent))]
[JsonSerializable(typeof(PromptSuggestionEvent))]
[JsonSerializable(typeof(AssistantMessageStartedEvent))]
[JsonSerializable(typeof(BlockStartedEvent))]
[JsonSerializable(typeof(TextDeltaEvent))]
[JsonSerializable(typeof(ThinkingDeltaEvent))]
[JsonSerializable(typeof(BlockCompletedEvent))]
[JsonSerializable(typeof(ToolCallEvent))]
[JsonSerializable(typeof(ToolResultEvent))]
[JsonSerializable(typeof(PermissionRequestedEvent))]
[JsonSerializable(typeof(PermissionCancelledEvent))]
[JsonSerializable(typeof(FolderMoveApprovedEvent))]
[JsonSerializable(typeof(PermissionModeChangedEvent))]
[JsonSerializable(typeof(ModelChangedEvent))]
[JsonSerializable(typeof(StatusEvent))]
[JsonSerializable(typeof(HookContextEvent))]
[JsonSerializable(typeof(ContextUsageEvent))]
[JsonSerializable(typeof(ContextCompactedEvent))]
[JsonSerializable(typeof(TurnCompletedEvent))]
[JsonSerializable(typeof(AgentErrorEvent))]
[JsonSerializable(typeof(ProcessExitedEvent))]
[JsonSerializable(typeof(RelayAnsweredEvent))]
[JsonSerializable(typeof(RelayContextEvent))]
[JsonSerializable(typeof(RelayPromptEvent))]
public sealed partial class DaemonJsonContext : JsonSerializerContext;
