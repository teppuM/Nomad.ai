using Nomad.Core.Agents;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Daemon-side <see cref="IChatDirectory"/> backing <c>list_chats</c>, <c>send_to_chat</c>, and
/// <c>end_goal</c> across all sessions hosted in <c>Nomad.Daemon</c>.
/// </summary>
public sealed class DaemonChatDirectory : IChatDirectory
{
    private const int MaxSends = 10;
    private static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(5);

    private readonly ISessionHost _host;
    private readonly Func<string, string, string?, string> _titleResolver;
    private readonly Lock _rateLock = new();
    private readonly Dictionary<string, Queue<DateTime>> _sends = new(StringComparer.Ordinal);

    public DaemonChatDirectory(
        ISessionHost host,
        Func<string, string, string?, string>? titleResolver = null)
    {
        _host = host;
        _titleResolver = titleResolver ?? ((sessionId, _, _) => sessionId);
    }

    /// <summary>
    /// Creates a title resolver that looks up real chat titles from <paramref name="settingsPath"/>
    /// (for Antigravity sessions) and <paramref name="store"/> (for Claude Code transcripts),
    /// refreshing when files change so renames show up without restarting the daemon.
    /// </summary>
    public static Func<string, string, string?, string> CreateTitleResolver(SessionStore store, string settingsPath)
    {
        var cacheLock = new Lock();
        var storeCacheWarmed = false;
        var titlesBySessionId = new Dictionary<string, string>(StringComparer.Ordinal);
        DateTime lastStoreScanUtc = default;
        DateTime lastSettingsWriteUtc = default;
        NomadSettings? cachedSettings = null;

        NomadSettings LoadSettingsLocked()
        {
            DateTime writeUtc = default;
            try
            {
                if (File.Exists(settingsPath))
                {
                    writeUtc = File.GetLastWriteTimeUtc(settingsPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (cachedSettings is null || writeUtc != lastSettingsWriteUtc)
            {
                if (SettingsStore.TryLoad(settingsPath, out var loaded) && loaded is not null)
                {
                    cachedSettings = loaded;
                    lastSettingsWriteUtc = writeUtc;
                }
            }

            return cachedSettings ?? new NomadSettings();
        }

        void RefreshStoreLocked()
        {
            try
            {
                if (!storeCacheWarmed)
                {
                    storeCacheWarmed = true;
                    store.LoadCache();
                }

                var scanned = store.Scan();
                var next = new Dictionary<string, string>(scanned.Count, StringComparer.Ordinal);
                foreach (var summary in scanned)
                {
                    if (!string.IsNullOrWhiteSpace(summary.Title))
                    {
                        next[summary.SessionId] = NormalizeTitle(summary.Title);
                    }
                }

                titlesBySessionId = next;
                lastStoreScanUtc = DateTime.UtcNow;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return (sessionId, backend, _) =>
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return "";
            }

            lock (cacheLock)
            {
                var settings = LoadSettingsLocked();
                if (settings.AntigravitySessions.TryGetValue(sessionId, out var agy)
                    && !string.IsNullOrWhiteSpace(agy.Title))
                {
                    return NormalizeTitle(agy.Title);
                }

                if (string.Equals(AgentBackends.Normalize(backend), AgentBackends.ClaudeCode, StringComparison.Ordinal))
                {
                    var now = DateTime.UtcNow;
                    if (now - lastStoreScanUtc > TimeSpan.FromSeconds(5))
                    {
                        RefreshStoreLocked();
                    }

                    if (titlesBySessionId.TryGetValue(sessionId, out var title))
                    {
                        return title;
                    }
                }
            }

            return sessionId;
        };
    }

    public Task<IReadOnlyList<ChatInfo>> ListAsync(string? callerKey)
    {
        IReadOnlyList<ChatInfo> list = DistinctOtherSnapshots(callerKey)
            .Select(ToChatInfo)
            .ToList();
        return Task.FromResult(list);
    }

    public async Task<string> SendAsync(string? callerKey, string target, string message)
    {
        var sender = callerKey is null ? null : _host.Find(callerKey);
        var (targetRuntime, targetTitle) = FindTarget(callerKey, sender, target);

        if (callerKey is not null && !TryCountSend(callerKey))
        {
            throw new ChatMessageException($"This chat has sent {MaxSends} messages in the last {SendWindow.TotalMinutes:0} minutes. " +
                "Stop and tell the user, in case the chats are answering each other in a loop.");
        }

        if (!targetRuntime.IsProcessRunning)
        {
            throw new ChatMessageException($"\"{targetTitle}\" is not running right now, so the message could not be delivered.");
        }

        var senderInfo = sender is { SessionId: { } sid }
            ? new ChatInfo(
                sid,
                ResolveTitle(sid, sender.Backend, sender.WorkingDirectory),
                sender.DisplayName,
                sender.WorkingDirectory,
                sender.IsTurnRunning ? "working" : "idle")
            : null;
        var envelope = ChatTools.Envelope(senderInfo, message);

        try
        {
            if (targetRuntime.IsTurnRunning && targetRuntime.CanSteer)
            {
                await targetRuntime.SteerAsync(envelope, null, Guid.NewGuid().ToString()).ConfigureAwait(false);
                return $"Delivered into \"{targetTitle}\"'s running turn: it reads it at its next step.";
            }

            if (targetRuntime is SessionRuntime sr)
            {
                sr.AutoDrainQueueWhenIdle = true;
                var queued = await sr.EnqueueOrSendAsync(envelope, from: senderInfo?.Title).ConfigureAwait(false);
                return queued
                    ? $"Queued for \"{targetTitle}\": it is in a turn and gets the message when that ends."
                    : $"Delivered to \"{targetTitle}\", which is working on it now.";
            }

            if (targetRuntime.IsTurnRunning)
            {
                throw new ChatMessageException($"\"{targetTitle}\" is busy in a turn and cannot accept a mid-turn message right now.");
            }

            await targetRuntime.SendPromptAsync(envelope).ConfigureAwait(false);
            return $"Delivered to \"{targetTitle}\", which is working on it now.";
        }
        catch (ChatMessageException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ChatMessageException($"\"{targetTitle}\" could not be sent the message: {ex.Message}");
        }
    }

    private (ISessionRuntime Runtime, string Title) FindTarget(string? callerKey, ISessionRuntime? sender, string target)
    {
        var trimmedTarget = target.Trim();
        var others = DistinctOtherSnapshots(callerKey)
            .Select(s => (Snapshot: s, Title: ResolveTitle(s.SessionId!, s.Backend, s.WorkingDirectory)))
            .ToList();

        var matches = others
            .Where(x => string.Equals(x.Snapshot.SessionId, trimmedTarget, StringComparison.OrdinalIgnoreCase)
                || string.Equals(x.Snapshot.Key, trimmedTarget, StringComparison.Ordinal))
            .ToList();

        if (matches.Count == 0)
        {
            matches = others
                .Where(x => string.Equals(x.Title.Trim(), trimmedTarget, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (matches.Count == 0)
        {
            throw new ChatMessageException($"No other active daemon chat has the id or title \"{target}\". Call list_chats for the open ones.");
        }

        if (matches.Count > 1)
        {
            throw new ChatMessageException($"{matches.Count} chats are titled \"{target}\". Use an id from list_chats.");
        }

        var chosen = matches[0];
        var runtime = _host.Find(chosen.Snapshot.Key) ?? _host.FindBySessionId(chosen.Snapshot.SessionId!);
        if (runtime is null || ReferenceEquals(runtime, sender))
        {
            throw new ChatMessageException($"No other active daemon chat has the id or title \"{target}\". Call list_chats for the open ones.");
        }

        return (runtime, chosen.Title);
    }

    /// <summary>
    /// Deduplicates snapshots by <see cref="SessionSnapshot.SessionId"/> (preferring running over stopped,
    /// then active turns, then most recent activity) so a stopped runtime and a resumed runtime for the same
    /// session never appear twice or block addressing that session by id.
    /// </summary>
    private IEnumerable<SessionSnapshot> DistinctOtherSnapshots(string? callerKey)
    {
        var bySessionId = new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _host.ListSnapshots())
        {
            if (string.Equals(s.Key, callerKey, StringComparison.Ordinal) || s.SessionId is null)
            {
                continue;
            }

            if (!bySessionId.TryGetValue(s.SessionId, out var existing) || IsPreferred(s, existing))
            {
                bySessionId[s.SessionId] = s;
            }
        }

        return bySessionId.Values;
    }

    private static bool IsPreferred(SessionSnapshot candidate, SessionSnapshot existing)
    {
        if (candidate.IsProcessRunning != existing.IsProcessRunning)
        {
            return candidate.IsProcessRunning;
        }

        if (candidate.IsTurnRunning != existing.IsTurnRunning)
        {
            return candidate.IsTurnRunning;
        }

        return candidate.LastActivityUtc > existing.LastActivityUtc;
    }

    private ChatInfo ToChatInfo(SessionSnapshot s) => new(
        s.SessionId!,
        ResolveTitle(s.SessionId!, s.Backend, s.WorkingDirectory),
        AgentBackends.Name(s.Backend),
        s.WorkingDirectory,
        s.IsTurnRunning ? "working" : s.IsProcessRunning ? "idle" : "stopped");

    private string ResolveTitle(string sessionId, string backend, string? folder)
    {
        var resolved = _titleResolver(sessionId, backend, folder);
        return string.IsNullOrWhiteSpace(resolved) ? sessionId : resolved;
    }

    private static string NormalizeTitle(string title)
    {
        var oneLine = title.ReplaceLineEndings(" ").Trim();
        return oneLine.Length <= 80 ? oneLine : oneLine[..79].TrimEnd() + "…";
    }

    private bool TryCountSend(string callerKey)
    {
        lock (_rateLock)
        {
            if (!_sends.TryGetValue(callerKey, out var times))
            {
                _sends[callerKey] = times = new Queue<DateTime>();
            }

            var now = DateTime.UtcNow;
            while (times.Count > 0 && now - times.Peek() > SendWindow)
            {
                times.Dequeue();
            }

            if (times.Count >= MaxSends)
            {
                return false;
            }

            times.Enqueue(now);
            return true;
        }
    }
}
