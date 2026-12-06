using Nomad.Core.Agents;
using Nomad.Core.Antigravity;
using Nomad.Core.Codex;
using Nomad.Core.Hub;
using Nomad.Core.OpenCode;
using Nomad.Core.Process;
using Nomad.Core.Runtime;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Daemon;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // An agent (Antigravity, Codex) started this copy as its chat-tools bridge: relay stdio to the daemon's pipe.
        if (args is [ChatBridge.Argument, var bridgePipe, var bridgeChatKey])
        {
            return ChatBridge.Relay(bridgePipe, bridgeChatKey);
        }

        SavedPath.Refresh();

        var pipeName = DaemonProtocol.DefaultPipeName();
        string? settingsPath = null;
        string? rawLogPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--pipe":
                    var candidate = Next();
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        pipeName = candidate;
                    }

                    break;
                case "--settings":
                    var settingsCandidate = Next();
                    if (!string.IsNullOrWhiteSpace(settingsCandidate))
                    {
                        settingsPath = Path.GetFullPath(settingsCandidate);
                    }

                    break;
                case "--log":
                    var logCandidate = Next();
                    if (!string.IsNullOrWhiteSpace(logCandidate))
                    {
                        rawLogPath = Path.GetFullPath(logCandidate);
                    }

                    break;
            }
        }

        using var singleInstance = new Mutex(initiallyOwned: true, name: @"Local\Nomad.Daemon." + pipeName, out var createdNew);
        if (!createdNew)
        {
            return 0;
        }

        settingsPath ??= SettingsStore.DefaultPath;

        var settings = SettingsStore.Load(settingsPath);
        OpenCodeServer.CliPath = settings.OpenCodePath;
        CodexServer.CliPath = settings.CodexPath;
        AntigravityBackend.CliPath = settings.AntigravityPath;

        var settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? AppContext.BaseDirectory;
        var store = new SessionStore(cachePath: Path.Combine(settingsDirectory, "sessions-cache.json"));

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        await using var host = new SessionHost(store, rawLogPath);
        var resolveTitle = DaemonChatDirectory.CreateTitleResolver(store, settingsPath);
        var desk = new DaemonAgentDesk(host, resolveTitle);
        ChatTools.Directory = new DaemonChatDirectory(host, resolveTitle);
        AgentTools.Desk = desk;
        ChatBridge.Listen();

        await using var hub = new DaemonHubService(host, store, settingsPath);
        await hub.StartAsync().ConfigureAwait(false);

        await using var server = new DaemonPipeServer(host, pipeName, onShutdownRequested: () => shutdownCts.Cancel(), hub: hub);
        desk.Server = server;
        server.Start();

        try
        {
            await Task.Delay(Timeout.Infinite, shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // Stop sessions first so connected desktop clients receive ProcessExitedEvent before the pipe closes.
        await host.ShutdownAllAsync().ConfigureAwait(false);
        return 0;
    }

    private sealed class DaemonAgentDesk(ISessionHost host, Func<string, string, string?, string> resolveTitle) : IAgentDesk
    {
        public DaemonPipeServer? Server { get; set; }

        public Task<DeskChat?> FindAsync(string? callerKey)
        {
            if (string.IsNullOrWhiteSpace(callerKey) || host.Find(callerKey) is not { } runtime)
            {
                return Task.FromResult<DeskChat?>(null);
            }

            var id = runtime.SessionId ?? runtime.Key;
            var title = runtime.SessionId is { } sid ? resolveTitle(sid, runtime.Backend, runtime.WorkingDirectory) : id;
            var info = new ChatInfo(id, title, runtime.DisplayName, runtime.WorkingDirectory, runtime.IsTurnRunning ? "working" : "idle");
            return Task.FromResult<DeskChat?>(new DeskChat(info, runtime.PermissionMode ?? "default", runtime.AgentToolsStopped));
        }

        public Task ShowFileAsync(string callerKey, string path, string? caption)
        {
            var runtime = host.Find(callerKey);
            if (runtime is SessionRuntime sr)
            {
                sr.Transcript.RecordSentFile(path, caption);
            }

            Server?.BroadcastShowFile(callerKey, runtime?.SessionId, path, caption);
            return Task.CompletedTask;
        }

        public Task<string> NotifyAsync(string callerKey, string title, string message)
        {
            var runtime = host.Find(callerKey);
            if (runtime is SessionRuntime sr)
            {
                sr.Transcript.RecordNotice($"Notification — {title}: {message}");
            }

            var delivered = Server?.BroadcastNotify(callerKey, runtime?.SessionId, title, message) == true;
            return Task.FromResult(delivered
                ? "a Windows notification on the PC, and a line in this chat (which the phone view and the phone app show)."
                : "recorded in the chat by the daemon (no desktop Nomad window is currently open to show a Windows toast).");
        }
    }
}
