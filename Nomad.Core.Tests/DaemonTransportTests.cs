using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Runtime;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Core.Tests;

/// <summary>
/// Real named-pipe transport tests for <see cref="DaemonPipeServer"/> and <see cref="DaemonSessionHost"/>,
/// including mid-turn desktop detach and reattach catch-up.
/// </summary>
public sealed class DaemonTransportTests
{
    [Fact]
    public async Task MidTurnDetachAndReattachKeepsSessionAliveAndReplaysEvents()
    {
        var pipeName = "nomad-daemon-test-" + Guid.NewGuid().ToString("N");
        var fake = new FakeDaemonBackend();
        var shutdownSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var serverHost = new SessionHost(backendFactory: _ => fake);
        await using var server = new DaemonPipeServer(serverHost, pipeName, onShutdownRequested: () => shutdownSignal.TrySetResult());
        server.Start();

        // Client 1 starts a chat and kicks off a turn, then detaches (simulating desktop window close).
        await using (var client1 = new DaemonSessionHost(pipeName))
        {
            await client1.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(client1.ServerInfo);
            Assert.Equal(DaemonProtocol.ProtocolVersion, client1.ServerInfo!.ProtocolVersion);

            var runtime1 = client1.GetOrCreate("chat-live", AgentBackends.ClaudeCode);
            var received1 = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime1.EventReceived += e =>
            {
                if (e is TextDeltaEvent td) received1.TrySetResult(td.Text);
            };

            Assert.True(await runtime1.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = Path.GetTempPath(), Model = "claude-opus" }).WaitAsync(TimeSpan.FromSeconds(3)));
            fake.Emit(new SessionStartedEvent("sess-77", "claude-opus", Path.GetTempPath(), "default", [], "1.0"));
            fake.Emit(new TurnStartedEvent("long task"));
            fake.Emit(new TextDeltaEvent("m1", 0, "part-1 ", null));

            Assert.Equal("part-1 ", await received1.Task.WaitAsync(TimeSpan.FromSeconds(3)));

            // Desktop closes: DetachAsync leaves the backend alive in the daemon.
            await client1.DetachAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.True(fake.IsProcessRunning);
        Assert.False(fake.Disposed);

        // Agent keeps working while no desktop window is attached.
        var perm = new PermissionRequest { RequestId = "perm-9", ToolName = "Bash" };
        fake.Emit(new TextDeltaEvent("m1", 0, "part-2", null));
        fake.Emit(new PermissionRequestedEvent(perm));

        // Client 2 (freshly restarted desktop window) connects, discovers the live session, and reattaches.
        await using var client2 = new DaemonSessionHost(pipeName);
        var remoteSessions = await client2.FetchRemoteSnapshotsAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var found = Assert.Single(remoteSessions);
        Assert.Equal("chat-live", found.Key);
        Assert.Equal("sess-77", found.SessionId);
        Assert.True(found.IsProcessRunning);
        Assert.True(found.IsTurnRunning);
        Assert.Single(found.PendingPermissions, p => p.RequestId == "perm-9");

        var (runtime2, snapshot) = await client2.AttachAsync(found.Key, found.Backend).WaitAsync(TimeSpan.FromSeconds(3));
        var replayedTexts = snapshot.BufferedEvents
            .Select(e => e.Event)
            .OfType<TextDeltaEvent>()
            .Select(t => t.Text)
            .ToList();
        Assert.Equal(["part-1 ", "part-2"], replayedTexts);

        // Client 2 answers the permission and receives the live turn completion.
        var turnDone = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource<ProcessExitedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime2.EventReceived += e =>
        {
            if (e is TurnCompletedEvent done) turnDone.TrySetResult(done.Result);
            if (e is ProcessExitedEvent x) exited.TrySetResult(x);
        };
        runtime2.CompleteAttach();

        await runtime2.RespondAsync(perm, new PermissionDecision(PermissionChoice.Allow)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("perm-9", fake.LastAnsweredRequestId);

        fake.Emit(new TurnCompletedEvent(new TurnResult { ContextTokens = 9_000 }));
        var completed = await turnDone.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(9_000, completed.ContextTokens);
        Assert.False(runtime2.IsTurnRunning);

        // Explicit daemon shutdown signals the server to exit and delivers a clean ProcessExitedEvent to attached clients.
        await client2.ShutdownAllAsync().WaitAsync(TimeSpan.FromSeconds(3));
        await shutdownSignal.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var exitEvent = await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(exitEvent.Expected);
        Assert.False(runtime2.IsProcessRunning);
    }

    [Fact]
    public void DaemonEventCodecRoundTripsHostOnlyAndStructuredEvents()
    {
        using var doc = JsonDocument.Parse("""{"command":"dir"}""");
        var events = new AgentEvent[]
        {
            new AccountInfoEvent("pro", "user@example.com", [new ModelInfo { Value = "m1", DisplayName = "Model 1" }]),
            new HookContextEvent("hook context", "u1"),
            new ContextUsageEvent(42_000),
            new SubagentStateEvent("a1", "running", "check", "opus", null),
            new ToolCallEvent("t1", "Bash", doc.RootElement.Clone(), null) { IsShellCommand = true },
            new PermissionRequestedEvent(new PermissionRequest { RequestId = "r1", ToolName = "Edit" }),
        };

        for (var i = 0; i < events.Length; i++)
        {
            var envelope = new SessionEventEnvelope(i + 1, 2, events[i]);
            var wire = DaemonEventCodec.ToWire(envelope);
            Assert.NotNull(wire);

            var decoded = DaemonEventCodec.FromWire(wire!);
            Assert.NotNull(decoded);
            Assert.Equal(i + 1, decoded!.Sequence);
            Assert.Equal(2, decoded.ProcessGeneration);
            Assert.Equal(events[i].GetType(), decoded.Event.GetType());
        }
    }

    [Fact]
    public void DaemonLauncherStagesIntoContentHashedFolderAndCleansUpOldVersions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "nomad-daemon-stage-" + Guid.NewGuid().ToString("N")[..8]);
        var appDaemonDir = Path.Combine(tempRoot, "app", "daemon");
        var runtimeRoot = Path.Combine(tempRoot, "runtime");
        Directory.CreateDirectory(appDaemonDir);

        try
        {
            var sourceExe = Path.Combine(appDaemonDir, DaemonLauncher.ExecutableName);
            File.WriteAllText(sourceExe, "binary-v1");

            var staged1 = DaemonLauncher.StageForLaunch(sourceExe, runtimeRoot);
            Assert.NotEqual(sourceExe, staged1);
            Assert.True(File.Exists(staged1));
            Assert.StartsWith(runtimeRoot, staged1, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("binary-v1", File.ReadAllText(staged1));

            // Idempotent when called again with the same binary.
            var staged1Again = DaemonLauncher.StageForLaunch(sourceExe, runtimeRoot);
            Assert.Equal(staged1, staged1Again);

            // A newer binary with different contents stages into a new folder and cleans up the unused old folder.
            File.WriteAllText(sourceExe, "binary-v2-updated");
            var staged2 = DaemonLauncher.StageForLaunch(sourceExe, runtimeRoot);
            Assert.NotEqual(staged1, staged2);
            Assert.True(File.Exists(staged2));
            Assert.Equal("binary-v2-updated", File.ReadAllText(staged2));
            Assert.False(Directory.Exists(Path.GetDirectoryName(staged1)!));
        }
        finally
        {
            try
            {
                Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task DaemonPipeForwardsNotifyAndShowFileToConnectedDesktopClients()
    {
        var pipeName = "nomad-daemon-notify-" + Guid.NewGuid().ToString("N");
        await using var serverHost = new SessionHost();
        await using var server = new DaemonPipeServer(serverHost, pipeName);
        server.Start();

        await using var client = new DaemonSessionHost(pipeName);
        var notifyTcs = new TaskCompletionSource<DaemonNotifyPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileTcs = new TaskCompletionSource<DaemonShowFilePayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.NotifyRequested += p => notifyTcs.TrySetResult(p);
        client.ShowFileRequested += p => fileTcs.TrySetResult(p);

        await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.True(server.BroadcastNotify("k1", "s1", "Done", "Build finished."));
        Assert.True(server.BroadcastShowFile("k1", "s1", "C:/temp/out.png", "Screenshot"));

        var notify = await notifyTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var file = await fileTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("Done", notify.Title);
        Assert.Equal("Build finished.", notify.Message);
        Assert.Equal("C:/temp/out.png", file.Path);
        Assert.Equal("Screenshot", file.Caption);
    }

    [Fact]
    public async Task DaemonSessionHostReconnectsCleanlyAfterBrokenPipeWithoutThrowingOnDispose()
    {
        var pipeName = "nomad-daemon-reconnect-" + Guid.NewGuid().ToString("N");
        await using var client = new DaemonSessionHost(pipeName);

        await using (var serverHost1 = new SessionHost())
        await using (var server1 = new DaemonPipeServer(serverHost1, pipeName))
        {
            server1.Start();
            await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.NotNull(client.ServerInfo);
        }

        // Server 1 is now disposed (pipe broken). Starting server 2 on the same pipe and reconnecting
        // must cleanly dispose the broken StreamWriter without throwing IO_PipeBroken.
        await Task.Delay(100);
        await using var serverHost2 = new SessionHost();
        await using var server2 = new DaemonPipeServer(serverHost2, pipeName);
        server2.Start();

        await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var hub = await client.GetHubStateAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(hub);
    }

    [Fact]
    public async Task External_prompt_and_mobile_session_activity_push_to_connected_desktop_client()
    {
        var pipeName = "nomad-daemon-test-" + Guid.NewGuid().ToString("N")[..12];
        var backend = new FakeDaemonBackend();
        await using var serverHost = new SessionHost(backendFactory: _ => backend);
        await using var server = new DaemonPipeServer(serverHost, pipeName);
        server.Start();

        await using var client = new DaemonSessionHost(pipeName);
        var activityTcs = new TaskCompletionSource<DaemonSessionActivityPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SessionActivityReceived += a =>
        {
            if (a.Key == "mobile-chat-1" && a.IsTurnRunning)
            {
                activityTcs.TrySetResult(a);
            }
        };

        await client.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(3));

        // Simulate mobile starting a session directly in the daemon while desktop is already connected.
        var runtime = (SessionRuntime)serverHost.GetOrCreate("mobile-chat-1", AgentBackends.ClaudeCode);
        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = "E:/Work", ResumeSessionId = "sess-mobile-1" });
        backend.Emit(new SessionStartedEvent("sess-mobile-1", "opus", "E:/Work", "default", [], "1.0"));

        // Mobile sends a prompt through EnqueueOrSendAsync.
        var queued = await runtime.EnqueueOrSendAsync("Hello from phone", from: "Mobile");
        Assert.False(queued);

        // Desktop client must receive the pushed session_activity notification without polling.
        var activity = await activityTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("mobile-chat-1", activity.Key);
        Assert.Equal("sess-mobile-1", activity.SessionId);
        Assert.True(activity.IsProcessRunning);
        Assert.True(activity.IsTurnRunning);

        // Desktop attaches mid-turn and receives the buffered RemotePromptEvent for the phone prompt.
        var (proxy, snapshot) = await client.AttachAsync("mobile-chat-1", AgentBackends.ClaudeCode).WaitAsync(TimeSpan.FromSeconds(3));
        var remotePrompt = Assert.Single(snapshot.BufferedEvents.Select(e => e.Event).OfType<RemotePromptEvent>());
        Assert.Equal("Hello from phone", remotePrompt.Text);
        Assert.False(string.IsNullOrWhiteSpace(remotePrompt.Uuid));

        // SessionTranscript must not duplicate the user entry.
        var page = runtime.Transcript.GetPage(null, 20, "working", 0);
        var userEntries = page.Entries.Where(e => e.Kind == "user").ToList();
        Assert.Single(userEntries);
        Assert.Equal("Hello from phone", userEntries[0].Text);

        // A second phone prompt while desktop is already attached streams live as RemotePromptEvent.
        backend.Emit(new TurnCompletedEvent(new TurnResult { ContextTokens = 100 }));
        var livePromptTcs = new TaskCompletionSource<RemotePromptEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.EnvelopedEventReceived += env =>
        {
            if (env.Event is RemotePromptEvent rp && rp.Text == "Follow up from phone")
            {
                livePromptTcs.TrySetResult(rp);
            }
        };
        proxy.CompleteAttach();

        await runtime.EnqueueOrSendAsync("Follow up from phone", from: "Mobile");
        var livePrompt = await livePromptTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("Follow up from phone", livePrompt.Text);

        // AttachAsync on a removed session must fail without resurrecting a zombie runtime in the daemon.
        await serverHost.RemoveAsync("mobile-chat-1");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.AttachAsync("mobile-chat-1", AgentBackends.ClaudeCode).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(serverHost.Find("mobile-chat-1"));
    }

    [Fact]
    public async Task DaemonChatDirectory_lists_real_titles_and_sends_by_exact_title()
    {
        var sentToB = new List<string>();
        var backends = new Dictionary<string, FakeDaemonBackend>(StringComparer.Ordinal);
        await using var host = new SessionHost(backendFactory: _ =>
        {
            var fb = new FakeDaemonBackend();
            backends["b" + backends.Count] = fb;
            return fb;
        });

        var runtimeA = (SessionRuntime)host.GetOrCreate("key-a", AgentBackends.ClaudeCode);
        await runtimeA.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = "E:/Work", ResumeSessionId = "sess-a" });
        backends["b0"].Emit(new SessionStartedEvent("sess-a", "opus", "E:/Work", "default", [], "1.0"));

        var runtimeB = (SessionRuntime)host.GetOrCreate("key-b", AgentBackends.Antigravity);
        await runtimeB.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = "E:/Work", ResumeSessionId = "sess-b" });
        backends["b1"].OnSend = text => sentToB.Add(text);
        backends["b1"].Emit(new SessionStartedEvent("sess-b", "gemini", "E:/Work", "default", [], "1.0"));

        var titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sess-a"] = "Conversion Primary",
            ["sess-b"] = "Vehicle Decks",
        };
        var directory = new DaemonChatDirectory(host, (id, _, _) => titles.GetValueOrDefault(id, id));

        // ListAsync returns real titles, excluding the caller.
        var list = await directory.ListAsync("key-a");
        var entry = Assert.Single(list);
        Assert.Equal("sess-b", entry.Id);
        Assert.Equal("Vehicle Decks", entry.Title);

        // SendAsync matches by exact title (case-insensitive) and stamps the sender's real title.
        var reply = await directory.SendAsync("key-a", "vehicle decks", "Please check the hull mesh.");
        Assert.Contains("\"Vehicle Decks\"", reply);
        var delivered = Assert.Single(sentToB);
        Assert.Contains("Conversion Primary", delivered);
        Assert.Contains("Please check the hull mesh.", delivered);

        // Ambiguous duplicate titles ask the caller to use an id from list_chats.
        var runtimeC = (SessionRuntime)host.GetOrCreate("key-c", AgentBackends.ClaudeCode);
        await runtimeC.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = "E:/Work", ResumeSessionId = "sess-c" });
        backends["b2"].Emit(new SessionStartedEvent("sess-c", "opus", "E:/Work", "default", [], "1.0"));
        titles["sess-c"] = "Vehicle Decks";

        var ex = await Assert.ThrowsAsync<ChatMessageException>(() => directory.SendAsync("key-a", "Vehicle Decks", "hi"));
        Assert.Contains("2 chats are titled", ex.Message);

        // CreateTitleResolver reads Antigravity titles from settings.json and picks up renames.
        var tempDir = Path.Combine(Path.GetTempPath(), "nomad-title-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var settings = new NomadSettings();
            settings.AntigravitySessions["sess-agy"] = new SessionSummary("sess-agy", "", "E:/Work", "Initial Title", DateTime.UtcNow, 0, Backend: AgentBackends.Antigravity);
            SettingsStore.Save(settings, settingsPath);

            var resolver = DaemonChatDirectory.CreateTitleResolver(new SessionStore(), settingsPath);
            Assert.Equal("Initial Title", resolver("sess-agy", AgentBackends.Antigravity, "E:/Work"));

            // Ensure write timestamp advances before saving a rename.
            settings.AntigravitySessions["sess-agy"] = new SessionSummary("sess-agy", "", "E:/Work", "Renamed Title", DateTime.UtcNow, 0, Backend: AgentBackends.Antigravity);
            SettingsStore.Save(settings, settingsPath);
            File.SetLastWriteTimeUtc(settingsPath, DateTime.UtcNow.AddSeconds(2));
            Assert.Equal("Renamed Title", resolver("sess-agy", AgentBackends.Antigravity, "E:/Work"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private sealed class FakeDaemonBackend : IAgentBackend, ISteerableBackend
    {
        public string DisplayName => "Fake Daemon";
        public string? SessionId { get; private set; }
        public bool IsProcessRunning { get; private set; }
        public bool IsTurnRunning { get; private set; }
        public bool CanSteer => IsTurnRunning;
        public bool Disposed { get; private set; }
        public string? LastAnsweredRequestId { get; private set; }

        public event Action<AgentEvent>? EventReceived;

        public void Emit(AgentEvent e)
        {
            if (e is SessionStartedEvent s) SessionId = s.SessionId;
            if (e is TurnStartedEvent) IsTurnRunning = true;
            if (e is TurnCompletedEvent or ProcessExitedEvent) IsTurnRunning = false;
            EventReceived?.Invoke(e);
        }

        public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
        {
            SessionId ??= options.ResumeSessionId;
            IsProcessRunning = true;
            return Task.CompletedTask;
        }

        public Action<string>? OnSend { get; set; }

        public Task SendPromptAsync(string text, string? uuid = null, IReadOnlyList<PromptImage>? images = null, CancellationToken cancellationToken = default)
        {
            OnSend?.Invoke(text);
            return Task.CompletedTask;
        }
        public Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default)
        {
            LastAnsweredRequestId = request.RequestId;
            return Task.CompletedTask;
        }

        public Task InterruptAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) => Task.FromResult<string?>("Generated");
        public Task<RemoteControlInfo?> SetRemoteControlAsync(bool enabled, string? name, string? reattachSessionId = null, CancellationToken cancellationToken = default) => Task.FromResult<RemoteControlInfo?>(null);

        public Task StopAsync()
        {
            IsProcessRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsProcessRunning = false;
            return ValueTask.CompletedTask;
        }
    }
}
