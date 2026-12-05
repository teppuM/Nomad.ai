using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nomad.App.Infrastructure;
using Nomad.Core.Agents;
using Nomad.Core.Codex;
using Nomad.Core.Git;
using Nomad.Core.Hub;
using Nomad.Core.OpenCode;
using Nomad.Core.Runtime;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;
using Nomad.Core.Text;

namespace Nomad.App.ViewModels;

/// <summary>Where a prompt from elsewhere went: into the running turn, into the queue behind it, or out as a prompt now.</summary>
public enum MessageDelivery
{
    IntoTurn,
    Queued,
    Sent,

    /// <summary>It couldn't be sent (the chat shows why); nothing waits.</summary>
    Failed,

    /// <summary>The session runs in another Nomad window or a terminal, which keeps it.</summary>
    RunningElsewhere,
}

public enum AgentState
{
    Idle,
    Running,
    Done,
    Error,
    Interrupted,
}

/// <summary>
/// One session: its transcript, composer, status row and (when running) its agent process.
/// All members are used on the UI thread; agent events are marshalled here.
/// </summary>
public sealed partial class SessionViewModel : ObservableObject
{
    private const int MaxResultChars = 20_000;

    /// <summary>
    /// Claude's tool for suggesting a side task as a chat of its own (Nomad.Core's NewChatTool).
    /// </summary>
    private const string NewChatToolName = "mcp__nomad_session__suggest_new_chat";

    private readonly MainViewModel _main;
    private readonly Dictionary<string, ToolCallItem> _calls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ToolGroupItem> _groupOfCall = new(StringComparer.Ordinal);
    private readonly Dictionary<(string MessageId, int Index), TranscriptItem> _blocks = [];
    private IAgentBackend? _backend;
    private Action<SessionEventEnvelope>? _runtimeEventHandler;
    private ToolGroupItem? _openGroup;
    private bool _restartRequired;

    // Rewind / fork: where the next process resumes (null: the whole transcript), and from which
    // session a fork starts. Kept until a prompt went out in a process started with them.
    private string? _resumeAt;
    private string? _forkFrom;

    /// <summary>
    /// The session a rewind to the first prompt dropped: the next prompt starts a new one, which takes its row.
    /// </summary>
    private string? _replaces;
    private UserMessageItem? _unseen;
    private bool _suppressModeSync;
    private int _turnToolCount;

    public SessionViewModel(MainViewModel main, string? folder, string? backend = null)
    {
        _main = main;
        Folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
        Backend = backend ?? AgentBackends.Normalize(main.Settings.DefaultBackend);
        Model = DefaultModelFor(Backend);
        PermissionMode = DefaultMode();
        Effort = main.EffortFor(Model);
        IsRemoteControl = main.Settings.RemoteControlByDefault;
        Files.SetFolder(Folder);

        // "Ask about this" in the Files view: the quote joins what is typed, and the chat comes up to ask.
        Files.AskRequested += AddToComposer;
        RebuildOptions();
        RefreshFolders();
        if (!IsOpenCode || OpenCodeServer.Current is not null) LoadCatalog();
    }

    /// <summary>The model a new session on <paramref name="backend"/> starts with.</summary>
    private string DefaultModelFor(string backend) => backend switch
    {
        AgentBackends.OpenCode => _main.Settings.OpenCodeModel ?? OpenCodeCatalog.DefaultModel ?? "",
        AgentBackends.Codex => _main.Settings.CodexModel ?? CodexCatalog.DefaultModel ?? "",
        AgentBackends.Antigravity => _main.Settings.AntigravityModel ?? Nomad.Core.Antigravity.AntigravityBackend.DefaultModel,
        _ => _main.DefaultModel,
    };

    /// <summary>OpenCode's and Codex's models come from their servers: loaded once one is in use.</summary>
    internal void LoadCatalog()
    {
        if (IsOpenCode)
        {
            _ = _main.LoadOpenCodeCatalogAsync();
        }
        else if (IsCodex)
        {
            _ = _main.LoadCodexCatalogAsync();
        }
    }

    /// <summary>Fills the model and mode menus for the session's agent (OpenCode's models filtered by <see cref="ModelFilter"/>).</summary>
    public void RebuildOptions()
    {
        ModelOptions.Clear();
        if (IsOpenCode)
        {
            // The favorites first, in the order starred (the first four with their keys), then the rest by provider.
            var query = ModelFilter.Trim();
            var favorites = Favorites;
            var matches = OpenCodeCatalog.Models.Where(m => query.Length == 0 || m.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || m.Id.Contains(query, StringComparison.OrdinalIgnoreCase) || m.ProviderName.Contains(query, StringComparison.OrdinalIgnoreCase));
            foreach (var m in matches.OrderBy(m => FavoriteRank(favorites, m.Id)))
            {
                var rank = FavoriteRank(favorites, m.Id);
                ModelOptions.Add(new MenuOption(m.Id, m.Name, m.ProviderName, rank < 4 ? rank + 1 : 0)
                {
                    CanFavorite = true,
                    IsFavorite = rank < favorites.Count,
                });
            }
        }
        else if (IsCodex)
        {
            // A handful of models: listed as Codex orders them, the first four with their keys, as Claude's are.
            var i = 0;
            foreach (var m in CodexCatalog.Models)
            {
                i++;
                ModelOptions.Add(new MenuOption(m.Id, m.Name, shortcut: i <= 4 ? i : 0));
            }
        }
        else if (IsAntigravity)
        {
            foreach (var model in Catalog.AvailableAntigravityModels(_main.Settings.AntigravityModels))
            {
                ModelOptions.Add(new MenuOption(model.Id, model.DisplayName, shortcut: model.Shortcut));
            }
        }
        else
        {
            foreach (var m in Catalog.Models)
            {
                ModelOptions.Add(new MenuOption(m.Id, m.DisplayName, shortcut: m.Shortcut));
            }
        }

        FillOtherModels();
        ModeOptions.Clear();
        foreach (var m in Catalog.Modes)
        {
            // OpenCode has no classifier to decide for the user ("auto"); Codex has its reviewer.
            if (SupportsMode(m.Id))
            {
                var description = Backend switch
                {
                    AgentBackends.OpenCode => Catalog.OpenCodeModeDescription(m.Id),
                    AgentBackends.Codex => Catalog.CodexModeDescription(m.Id),
                    AgentBackends.Antigravity => Catalog.AntigravityModeDescription(m.Id),
                    _ => null,
                };
                ModeOptions.Add(new MenuOption(m.Id, m.DisplayName, description ?? m.Description, m.Shortcut)
                {
                    IsDanger = m.Id == "bypassPermissions",
                });
            }
        }

        SyncOptions();
        FillChips();
        RefreshEffortStops();
        OnPropertyChanged(nameof(HasNoModels));
        OnPropertyChanged(nameof(NoModelsText));
    }

    /// <summary>
    /// The model menu's second list: the Claude models the CLI offers besides the four (as it last listed them), none
    /// for the other agents.
    /// </summary>
    private void FillOtherModels()
    {
        OtherModelOptions.Clear();
        if (IsClaudeCode)
        {
            foreach (var m in _main.Settings.ClaudeModels)
            {
                OtherModelOptions.Add(new MenuOption(m.Id, m.Name));
            }
        }

        OnPropertyChanged(nameof(HasOtherModels));
    }

    /// <summary>
    /// The status row's chips: Claude's four models, or Codex's first four or OpenCode's first four favorites (it may
    /// have hundreds of models), and the current model if it is none of them.
    /// </summary>
    private void FillChips()
    {
        if (IsClaudeCode)
        {
            FillClaudeChips();
            return;
        }

        var ids = ShortcutModels.ToList();
        if (!string.IsNullOrEmpty(Model) && !ids.Contains(Model, StringComparer.OrdinalIgnoreCase))
        {
            ids.Add(Model);
        }

        // The same chips (a model switch among them): only the selection moves, so the chips animate as Claude's do.
        if (ids.SequenceEqual(ChipModelOptions.Select(o => o.Id), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var o in ChipModelOptions)
            {
                o.IsSelected = string.Equals(o.Id, Model, StringComparison.OrdinalIgnoreCase);
            }

            return;
        }

        ChipModelOptions.Clear();
        for (var i = 0; i < ids.Count; i++)
        {
            ChipModelOptions.Add(new MenuOption(ids[i], Catalog.ModelName(ids[i]), OpenCodeCatalog.Find(ids[i])?.ProviderName, i < 4 && i < ShortcutModels.Count ? i + 1 : 0)
            {
                IsSelected = string.Equals(ids[i], Model, StringComparison.OrdinalIgnoreCase),
            });
        }
    }

    /// <summary>
    /// Claude's chips: the menu's four (the same options, so a switch among them only moves the selection), and the
    /// current model after them when it is one of the others.
    /// </summary>
    private void FillClaudeChips()
    {
        var chips = ModelOptions.Concat(OtherModelOptions.Where(o => o.IsSelected)).ToList();
        if (chips.SequenceEqual(ChipModelOptions)) return;

        ChipModelOptions.Clear();
        foreach (var o in chips)
        {
            ChipModelOptions.Add(o);
        }
    }

    /// <summary>The starred OpenCode models, in the order starred.</summary>
    private List<string> Favorites => _main.Settings.OpenCodeFavorites;

    /// <summary>Where a model sits among the favorites, or past them all when it is not one.</summary>
    private static int FavoriteRank(List<string> favorites, string id)
    {
        var index = favorites.FindIndex(f => string.Equals(f, id, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : int.MaxValue;
    }

    /// <summary>The models Ctrl+Shift+1…4 and F1…F4 pick: Claude's four, Codex's first four, or OpenCode's first four favorites.</summary>
    public IReadOnlyList<string> ShortcutModels => Backend switch
    {
        AgentBackends.OpenCode => [.. Favorites.Take(4)],
        AgentBackends.Codex => [.. CodexCatalog.Models.Take(4).Select(m => m.Id)],
        AgentBackends.Antigravity => [.. Catalog.AvailableAntigravityModels(_main.Settings.AntigravityModels).Select(m => m.Id)],
        _ => [.. Catalog.Models.Select(m => m.Id)],
    };

    /// <summary>Ctrl+Shift+N / FN: the model it picks, if there is one.</summary>
    public void SelectShortcutModel(int index)
    {
        if (ShortcutModels is var models && index >= 0 && index < models.Count)
        {
            SelectModelCommand.Execute(models[index]);
        }
    }

    /// <summary>The star on an OpenCode model's row.</summary>
    [RelayCommand]
    private void ToggleFavorite(string id) => _main.ToggleOpenCodeFavorite(id);

    /// <summary>
    /// A model was starred or unstarred (here or in another session): the stars and key hints change in place, so the
    /// open menu doesn't reorder under the pointer; the order follows the next time the list is built.
    /// </summary>
    public void OnOpenCodeFavoritesChanged()
    {
        if (!IsOpenCode)
        {
            return;
        }

        var favorites = Favorites;
        foreach (var o in ModelOptions)
        {
            var rank = FavoriteRank(favorites, o.Id);
            o.IsFavorite = rank < favorites.Count;
            o.ShortcutText = MenuOption.ShortcutFor(rank < 4 ? rank + 1 : 0);
        }

        FillChips();
        OnPropertyChanged(nameof(CompactModelPicker));
        OnPropertyChanged(nameof(ShowMenuEffort));
    }

    public ObservableCollection<TranscriptItem> Items { get; } = [];

    // ------------------------------------------------------------------ identity

    [ObservableProperty]
    public partial string? SessionId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TitleOrPlaceholder))]
    public partial string Title { get; set; } = "";

    /// <summary>
    /// The title supplied at launch, pending persistence once the first turn has written its session.
    /// </summary>
    public string? InitialTitle { get; set; }

    /// <summary>
    /// The GitHub pull request or issue this session was started for from the Pull requests &amp; issues page.
    /// </summary>
    public Nomad.Core.Git.WorkItem? WorkItem { get; set; }

    /// <summary>
    /// The name given with Rename while this window ran the session: written again when its CLI exits, since the
    /// CLI re-appends the title it knew to the transcript then.
    /// </summary>
    public string? RenamedTitle { get; set; }

    /// <summary>
    /// Names this window renamed the session away from: a CLI that never took a rename writes its old name back, and
    /// a scan can still find an earlier rename of Nomad's own on disk. Neither is a rename made elsewhere.
    /// </summary>
    public HashSet<string> SupersededTitles { get; } = new(StringComparer.Ordinal);

    /// <summary>No prompt sent and no history: the new-session view.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    [NotifyPropertyChangedFor(nameof(TitleOrPlaceholder))]
    [NotifyPropertyChangedFor(nameof(HasTitle))]
    [NotifyPropertyChangedFor(nameof(ShowWorktreeToggle))]
    [NotifyPropertyChangedFor(nameof(GitChipText))]
    [NotifyPropertyChangedFor(nameof(GitChipToolTip))]
    [NotifyPropertyChangedFor(nameof(ShowTitleGit))]
    [NotifyPropertyChangedFor(nameof(IsWorktreeSession))]
    [NotifyPropertyChangedFor(nameof(CanShowFiles))]
    [NotifyPropertyChangedFor(nameof(CanSwitchBackend), nameof(BackendToolTip))]
    public partial bool IsNew { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorktreeSession))]
    [NotifyPropertyChangedFor(nameof(WorktreeTitleToolTip))]
    [NotifyPropertyChangedFor(nameof(FolderName))]
    [NotifyPropertyChangedFor(nameof(HasFolder))]
    [NotifyPropertyChangedFor(nameof(CanShowFiles))]
    [NotifyPropertyChangedFor(nameof(FolderToolTip))]
    public partial string? Folder { get; set; }

    public string FolderName => MainViewModel.ProjectName(Folder);

    /// <summary>The folder is in a git repository: the git chip shows, and a new session can start in a worktree.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWorktreeToggle))]
    [NotifyPropertyChangedFor(nameof(ShowTitleGit))]
    public partial bool IsGitFolder { get; set; }

    /// <summary>F1…F4 pick the model (OpenCode: a favorite): only on the new-session screen, and only with the setting on.</summary>
    public bool ModelFunctionKeys => IsNew && _main.Settings.ModelFunctionKeys && ShortcutModels.Count > 0;

    public bool ShowWorktreeToggle => IsNew && IsGitFolder;

    /// <summary>A started session shows its branch (and worktree, if any) in the title bar instead of the status row.</summary>
    public bool ShowTitleGit => !IsNew && IsGitFolder;

    /// <summary>The session runs in a worktree of its repository (<c>.claude\worktrees</c>).</summary>
    public bool IsWorktreeSession => !IsNew && GitFolder is { } folder && GitInfo.WorktreeOwner(folder) is not null;

    public string WorktreeTitleToolTip => $"Worktree {GitFolder}";

    /// <summary>
    /// Where a started chat works now, when Claude moved there itself (a <c>cd</c> into a worktree, say): the title bar's
    /// branch and worktree follow it. The session stays in <see cref="Folder"/> (it resumes there, its files, its group).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorktreeSession), nameof(WorktreeTitleToolTip), nameof(GitChipText), nameof(GitChipToolTip))]
    public partial string? WorkFolder { get; set; }

    /// <summary>The checkout the git chip is about: where the chat works now.</summary>
    private string? GitFolder => IsNew ? Folder : WorkFolder ?? Folder;

    /// <summary>The folder's checked-out branch.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GitChipText))]
    public partial string GitBranch { get; set; } = "";

    /// <summary>A new session's worktree starts from this branch (null: the one checked out).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GitChipText))]
    public partial string? WorktreeFrom { get; set; }

    /// <summary>
    /// The git chip: a new session shows the branch it starts on (with Worktree on, the one the worktree starts from);
    /// a running one its worktree, if any, and branch.
    /// </summary>
    public string GitChipText =>
        IsNew ? (UseWorktree ? WorktreeFrom ?? GitBranch : GitBranch)
        : IsWorktreeSession ? $"worktree · {GitBranch}"
        : GitBranch;

    /// <summary>The branch the git chip is about: the worktree's start for a new session with Worktree on, else the checked-out one.</summary>
    private string ChipBranch => IsNew && UseWorktree ? WorktreeFrom ?? GitBranch : GitBranch;

    public string GitChipToolTip =>
        IsNew ? (UseWorktree ? "The branch the new worktree starts from" : "Switch branch")
        : IsWorktreeSession ? $"Worktree {GitFolder}, branch {GitBranch}"
        : $"Branch {GitBranch}";

    /// <summary>The branch menu: the local branches, newest first, filtered by <see cref="BranchFilter"/>.</summary>
    public ObservableCollection<MenuOption> MenuBranches { get; } = [];

    private IReadOnlyList<string> _branches = [];

    [ObservableProperty]
    public partial string BranchFilter { get; set; } = "";

    /// <summary>Why the last branch switch failed (shown in the branch menu).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBranchError))]
    public partial string BranchError { get; set; } = "";

    public bool HasBranchError => BranchError.Length > 0;

    partial void OnBranchFilterChanged(string value) => FillBranches();

    /// <summary>Reads the branches for the branch menu.</summary>
    public async Task LoadBranchesAsync()
    {
        BranchError = "";
        BranchFilter = "";
        _branches = Folder is { } folder ? await GitInfo.BranchesAsync(folder) : [];
        FillBranches();
    }

    private void FillBranches()
    {
        var selected = UseWorktree ? WorktreeFrom ?? GitBranch : GitBranch;
        var query = BranchFilter.Trim();
        MenuBranches.Clear();
        foreach (var b in _branches.Where(b => query.Length == 0 || b.Contains(query, StringComparison.OrdinalIgnoreCase)).Take(30))
        {
            MenuBranches.Add(new MenuOption(b, b) { IsSelected = b == selected });
        }
    }

    /// <summary>
    /// A branch picked in the menu: with Worktree on, the new worktree starts from it (the folder stays as it is);
    /// otherwise the folder switches to it. True when done; false leaves git's reason in <see cref="BranchError"/>.
    /// </summary>
    public async Task<bool> PickBranchAsync(string branch)
    {
        if (!IsNew || Folder is not { } folder)
        {
            return false;
        }

        if (UseWorktree)
        {
            WorktreeFrom = branch == GitBranch ? null : branch;
            OnPropertyChanged(nameof(GitChipToolTip));
            return true;
        }

        if (branch == GitBranch)
        {
            return true;
        }

        if (await GitInfo.SwitchBranchAsync(folder, branch) is { } error)
        {
            BranchError = error;
            return false;
        }

        await RefreshGitAsync();
        _ = _main.ProjectFor(folder).LoadAsync(refresh: true);
        return true;
    }

    /// <summary>Reads the folder's branch again (on a folder change, and after each turn: Claude may switch it, or move).</summary>
    public async Task RefreshGitAsync()
    {
        var home = Folder;
        var work = await ReadWorkFolderAsync();
        var folder = IsNew ? home : work ?? home;
        var status = folder is null ? null : await GitInfo.GetAsync(folder, 1, refresh: true);
        if (home != Folder)
        {
            return;
        }

        // The move and the branch it found show together.
        var moved = MoveWorkFolder(work);
        IsGitFolder = status is not null;
        GitChanges = status?.Changes ?? 0;
        GitBranch = status?.Branch ?? "";
        if (moved)
        {
            _main.OnSessionWorkFolderChanged(this);
        }
        OnPropertyChanged(nameof(GitChipToolTip));
        await RefreshAheadAsync();
    }

    /// <summary>Commits on the chip's branch not pushed to its upstream yet (shown as ↑N next to it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGitAhead))]
    [NotifyPropertyChangedFor(nameof(GitAheadToolTip))]
    public partial int GitAhead { get; set; }

    public bool HasGitAhead => GitAhead > 0;

    public string GitAheadToolTip => GitAhead == 1 ? "1 commit not pushed yet" : $"{GitAhead} commits not pushed yet";

    /// <summary>Files changed in the folder's checkout and not committed (shown as "N changed" after the branch).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGitChanges))]
    [NotifyPropertyChangedFor(nameof(GitChangesText))]
    [NotifyPropertyChangedFor(nameof(GitChangesToolTip))]
    public partial int GitChanges { get; set; }

    public bool HasGitChanges => GitChanges > 0;

    public string GitChangesText => $"{GitChanges} changed";

    public string GitChangesToolTip => GitChanges == 1 ? "1 file with uncommitted changes" : $"{GitChanges} files with uncommitted changes";

    private async Task RefreshAheadAsync()
    {
        var folder = GitFolder;
        var branch = ChipBranch;
        var ahead = folder is null || branch.Length == 0 || branch == "detached" ? 0 : await GitInfo.AheadAsync(folder, branch);
        if (folder == GitFolder && branch == ChipBranch)
        {
            GitAhead = ahead;
        }
    }

    partial void OnWorktreeFromChanged(string? value) => _ = RefreshAheadAsync();

    /// <summary>
    /// Where a started chat works now, from its transcript (each record has the folder it was made in); null: its
    /// <see cref="Folder"/>.
    /// </summary>
    private async Task<string?> ReadWorkFolderAsync()
    {
        if (IsNew || Backend != AgentBackends.ClaudeCode || SessionId is not { } id || Folder is not { } folder
            || TranscriptFile(id) is not { } file)
        {
            return WorkFolder;
        }

        string? current;
        try
        {
            current = await Task.Run(() => SessionStore.CurrentDirectory(file));
        }
        catch (IOException)
        {
            return WorkFolder; // Moved just now: found again next time.
        }

        return current is null ? WorkFolder
            : SameFolder(current, folder) ? null
            : current;
    }

    /// <summary>
    /// Follows Claude's own move. Into or out of a worktree while this window runs the chat it adds a notice, as its
    /// history shows on a reload. True when it moved.
    /// </summary>
    private bool MoveWorkFolder(string? work)
    {
        if (Folder is not { } folder || SameFolder(work ?? folder, WorkFolder ?? folder))
        {
            return false;
        }

        if (IsProcessRunning && GitInfo.WorktreeMoveNotice(WorkFolder ?? folder, work ?? folder) is { } notice)
        {
            CloseGroup(); // The tools after it start a group of their own, below it.
            Items.Add(new NoticeItem(notice));
        }

        WorkFolder = work;
        return true;
    }

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    private (string Id, string File)? _transcript;

    // EnterWorktree moves the transcript to the worktree's project folder: a path that is gone is looked up again.
    private string? TranscriptFile(string id)
    {
        if (_transcript is not { } known || known.Id != id || !File.Exists(known.File))
        {
            _transcript = _main.Store.FindTranscript(id) is { } found ? (id, found) : null;
        }

        return _transcript?.File;
    }

    /// <summary>Start the new session in a new worktree of the folder's repository (kept for the next ones too).</summary>
    public bool UseWorktree
    {
        get => _main.Settings.NewSessionWorktree;
        set
        {
            if (_main.Settings.NewSessionWorktree != value)
            {
                _main.Settings.NewSessionWorktree = value;
                _main.SaveSettings();
                OnPropertyChanged();
                OnPropertyChanged(nameof(GitChipText));
                OnPropertyChanged(nameof(GitChipToolTip));
                OnPropertyChanged(nameof(BranchMenuHeader));
                OnPropertyChanged(nameof(WorktreeToolTip));
                _ = RefreshAheadAsync();
            }
        }
    }

    /// <summary>
    /// Starts in its folder whatever the Worktree switch says: the pull requests and issues page's sessions, which it puts in
    /// a worktree itself or not.
    /// </summary>
    public bool StartsInPlace { get; init; }

    /// <summary>
    /// The session it was forked from (a side task Claude suggested there, started from its card), until it is first identified
    /// and the sidebar keeps the link.
    /// </summary>
    public string? ForkedFrom { get; set; }

    /// <summary>
    /// The tool-use id of the card it was started from, kept with the link once it is identified.
    /// </summary>
    public string? ForkedFromCall { get; set; }

    public string WorktreeToolTip => UseWorktree
        ? "Worktree on: starts in a new git worktree (.claude\\worktrees) on its own branch"
        : "Worktree off: starts in the folder itself";

    public string BranchMenuHeader => UseWorktree ? "Worktree starts from" : "Switch branch";

    public bool HasFolder => !string.IsNullOrEmpty(Folder);

    public string FolderToolTip => Folder ?? "Claude works in a new scratch folder";

    public ObservableCollection<MenuOption> AdditionalFolders { get; } = [];
    public string AdditionalFoldersLabel => AdditionalFolders.Count switch
    {
        0 => "Add folder",
        1 => "+1 folder",
        var count => $"+{count} folders",
    };

    public void AddFolders(IEnumerable<string> paths)
    {
        if (!CanChangeAdditionalFolders()) return;
        var count = AdditionalFolders.Count;
        foreach (var path in paths.Where(Directory.Exists).Select(Path.GetFullPath))
        {
            if (!IsFolder(path) && !AdditionalFolders.Any(f => string.Equals(f.Id.TrimEnd('\\', '/'), path.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)))
            {
                AdditionalFolders.Add(new MenuOption(path, Format.FolderName(path), toolTip: path));
            }
        }
        if (AdditionalFolders.Count != count) AdditionalFoldersChanged();
    }

    public void RemoveAdditionalFolder(MenuOption folder)
    {
        if (!CanChangeAdditionalFolders()) return;
        if (AdditionalFolders.Remove(folder)) AdditionalFoldersChanged();
    }

    private bool CanChangeAdditionalFolders()
    {
        if (!IsTurnRunning && !HasBackgroundWork && !_movingFolder) return true;
        Items.Add(new NoticeItem("Wait for the chat and its background tasks to finish before changing folders."));
        return false;
    }

    private void AdditionalFoldersChanged()
    {
        _restartRequired = true;
        OnPropertyChanged(nameof(AdditionalFoldersLabel));
        RememberAdditionalFolders();
    }

    private void RememberAdditionalFolders()
    {
        if (SessionId is not { } id) return;
        if (AdditionalFolders.Count == 0) _main.Settings.SessionAdditionalDirectories.Remove(id);
        else _main.Settings.SessionAdditionalDirectories[id] = AdditionalFolders.Select(f => f.Id).ToList();
        _main.SaveSettings();
    }

    private void LoadAdditionalFolders(string sessionId)
    {
        AdditionalFolders.Clear();
        foreach (var path in _main.Settings.SessionAdditionalDirectories.GetValueOrDefault(sessionId) ?? [])
        {
            AdditionalFolders.Add(new MenuOption(path, Format.FolderName(path), toolTip: path));
        }
        OnPropertyChanged(nameof(AdditionalFoldersLabel));
    }

    public bool HasTitle => !IsNew && !string.IsNullOrEmpty(Title);

    public string TitleOrPlaceholder => IsNew || string.IsNullOrEmpty(Title) ? "New session" : Title;

    // ------------------------------------------------------------------ configuration

    /// <summary>The agent this session runs on (AgentBackends): chosen on the new-session screen, then kept.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenCode), nameof(IsCodex), nameof(IsClaudeCode), nameof(BackendName), nameof(CompactModelPicker), nameof(UltracodeAvailable))]
    [NotifyPropertyChangedFor(nameof(ShowMenuEffort), nameof(ModelMenuWidth), nameof(BackendToolTip), nameof(Usage))]
    public partial string Backend { get; set; }

    public bool IsOpenCode => Backend == AgentBackends.OpenCode;

    public bool IsCodex => Backend == AgentBackends.Codex;

    /// <summary>
    /// Whether the session uses Google's CLI.
    /// </summary>
    private bool IsAntigravity => Backend == AgentBackends.Antigravity;

    /// <summary>Claude Code's own features show only then: fast mode, Ultracode, Remote Control, slash commands.</summary>
    public bool IsClaudeCode => Backend == AgentBackends.ClaudeCode;

    public string BackendName => AgentBackends.Name(Backend);

    /// <summary>
    /// The models narrate in their reasoning, so it shows as text (<see cref="ThinkingItem.IsNarration"/>). OpenCode always
    /// does; Codex narrates in messages of its own, and its reasoning is only short summaries. Claude and Antigravity do when
    /// Show thinking is on, so what they worked out is written out instead of folded away behind the commands that follow.
    /// </summary>
    private bool NarratesInThinking => IsOpenCode || ((IsClaudeCode || IsAntigravity) && _main.ShowThinking);

    /// <summary>The agent menu: every backend, the current one checked.</summary>
    public IReadOnlyList<MenuOption> BackendOptions { get; } =
        [.. AgentBackends.All.Select(b => new MenuOption(b.Id, b.Name, b.Description))];

    /// <summary>The agent can be switched only before the first prompt; a session keeps the one it started on.</summary>
    public bool CanSwitchBackend => IsNew;

    public string BackendToolTip => IsNew ? "Agent: the session runs on this" : $"This session runs on {BackendName}";

    /// <summary>OpenCode's model names are longer and come with their provider's.</summary>
    public double ModelMenuWidth => IsOpenCode ? 340 : IsCodex ? 270 : 250;

    /// <summary>The model menu's effort slider: in the compact picker, when the model has levels to choose from.</summary>
    public bool ShowMenuEffort => CompactModelPicker && HasEffortLevels;

    /// <summary>Why the model list is empty.</summary>
    public string NoModelsText => IsCodex
        ? _main.CodexError ?? "Loading Codex's models…"
        : _main.OpenCodeError is { } error ? error
        : OpenCodeCatalog.Models.Count == 0 ? "Loading OpenCode's models…"
        : "No model matches.";

    partial void OnBackendChanged(string oldValue, string newValue)
    {
        foreach (var o in BackendOptions)
        {
            o.IsSelected = o.Id == newValue;
        }

        if (oldValue is null)
        {
            return; // The constructor's first value: it sets up the rest itself.
        }

        ModelFilter = "";
        Model = DefaultModelFor(newValue);
        Effort = _main.EffortFor(Model);
        // Unpicked, the page follows the default (bypass when the user set it, also back from an agent without it).
        if (!_modePicked)
        {
            PermissionMode = DefaultMode();
        }
        else if (!SupportsMode(PermissionMode))
        {
            PermissionMode = "default";
        }

        RebuildOptions();
        LoadCatalog();
        _ = Usage.RefreshAsync();
    }

    [RelayCommand]
    private void SelectBackend(string id)
    {
        id = AgentBackends.Normalize(id);
        if (!IsNew || Backend == id)
        {
            return;
        }

        Backend = id;
        _main.Settings.DefaultBackend = id;
        _main.SaveSettings();
    }

    /// <summary>Narrows OpenCode's model list (connected providers may offer hundreds).</summary>
    [ObservableProperty]
    public partial string ModelFilter { get; set; } = "";

    partial void OnModelFilterChanged(string value)
    {
        if (IsOpenCode)
        {
            RebuildOptions();
        }
    }

    /// <summary>The models shown as chips on the status row.</summary>
    public ObservableCollection<MenuOption> ChipModelOptions { get; } = [];

    /// <summary>OpenCode or Codex lists no model (still loading, not installed, nothing connected, or nothing matches the filter).</summary>
    public bool HasNoModels => !IsClaudeCode && ModelOptions.Count == 0;

    /// <summary>OpenCode's catalogue arrived or changed: the menus follow, and a session without a model takes the default.</summary>
    public void OnOpenCodeCatalogChanged()
    {
        if (IsOpenCode)
        {
            OnCatalogChanged();
        }
    }

    /// <summary>Codex's models arrived: as <see cref="OnOpenCodeCatalogChanged"/>.</summary>
    public void OnCodexCatalogChanged()
    {
        if (IsCodex)
        {
            OnCatalogChanged();
        }
    }

    private void OnCatalogChanged()
    {
        if (string.IsNullOrEmpty(Model) && IsNew)
        {
            Model = DefaultModelFor(Backend);
        }

        ChipModelOptions.Clear(); // Their names are known now.
        RebuildOptions();
        OnPropertyChanged(nameof(ModelName));

        // The model's variants are known now: a new session takes the one last used with it, and none keeps one the
        // model doesn't have.
        if (IsNew || (Effort.Length > 0 && !EffortStops.Any(s => s.Id == Effort)))
        {
            _ = ApplyEffortAsync(_main.EffortFor(Model));
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelName))]
    [NotifyPropertyChangedFor(nameof(AgentMetaLine))]
    public partial string Model { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeName))]
    [NotifyPropertyChangedFor(nameof(IsBypass))]
    public partial string PermissionMode { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffortName))]
    [NotifyPropertyChangedFor(nameof(EffortLabel))]
    [NotifyPropertyChangedFor(nameof(HasEffort))]
    public partial string Effort { get; set; }

    [ObservableProperty]
    public partial bool FastMode { get; set; }

    /// <summary>Ultracode: Claude may start workflows (multi-agent runs) without being asked to in the prompt.</summary>
    [ObservableProperty]
    public partial bool Ultracode { get; set; }

    /// <summary>The account may run workflows (the CLI says so once a process runs): only then is Ultracode offered.</summary>
    public bool UltracodeAvailable => _main.UltracodeAvailable && IsClaudeCode;

    public void OnUltracodeAvailableChanged() => OnPropertyChanged(nameof(UltracodeAvailable));

    /// <summary>The size Claude's workflows aim for (an app setting): small | medium | large | unrestricted.</summary>
    public string WorkflowSize => _main.Settings.WorkflowSize ?? "medium";

    /// <summary>Remote Control is wanted: the running process is reachable from claude.ai and the phone.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteControlText))]
    public partial bool IsRemoteControl { get; set; }

    /// <summary>The session's claude.ai link while Remote Control is on and a process runs.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRemoteControlUrl))]
    [NotifyPropertyChangedFor(nameof(RemoteControlText))]
    public partial string? RemoteControlUrl { get; set; }

    /// <summary>The bridge's state: connected | reconnecting | failed | … (empty without a bridge).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRemoteConnected))]
    [NotifyPropertyChangedFor(nameof(RemoteControlText))]
    public partial string RemoteControlState { get; set; } = "";

    public bool HasRemoteControlUrl => !string.IsNullOrEmpty(RemoteControlUrl);

    public bool IsRemoteConnected => HasRemoteControlUrl && RemoteControlState is "connected" or "ready" or "";

    /// <summary>The Remote Control menu's status line.</summary>
    public string RemoteControlText => !IsRemoteControl
        ? "Off. This session is only in Nomad."
        : HasRemoteControlUrl
            ? RemoteControlState switch
            {
                "reconnecting" => "Reconnecting…",
                "failed" or "disconnected" => "Not connected",
                _ => "On. Continue it in the Claude app or on claude.ai.",
            }
            : IsNew
                ? "Turns on when the session starts."
                : "Turns on while Claude Code runs for this session.";

    public string ModelName => Catalog.ModelName(Model);

    public string ModeName => Catalog.ModeName(PermissionMode);

    public bool IsBypass => PermissionMode == "bypassPermissions";

    public string EffortName => string.IsNullOrEmpty(Effort) ? "" : Catalog.EffortName(Effort);

    public bool HasEffort => !string.IsNullOrEmpty(Effort);

    /// <summary>The effort row of the model menu ("Default" when the CLI decides).</summary>
    public string EffortLabel => Catalog.EffortName(Effort);

    // ------------------------------------------------------------------ menus

    public ObservableCollection<MenuOption> ModelOptions { get; } = [];

    /// <summary>
    /// The model menu's "Other models": Claude's newer and older versions besides the four (<see cref="FillOtherModels"/>).
    /// </summary>
    public ObservableCollection<MenuOption> OtherModelOptions { get; } = [];

    /// <summary>
    /// The model menu shows its "Other models" list.
    /// </summary>
    public bool HasOtherModels => OtherModelOptions.Count > 0;

    public ObservableCollection<MenuOption> ModeOptions { get; } = [];

    /// <summary>
    /// The effort slider's thumb, 0 (Low) to 4 (Max). It moves freely while dragged; the nearest stop
    /// becomes the effort, and <see cref="SnapEffort"/> settles the thumb on it when released.
    /// "Default" (no effort flag) sits at High, which is what the CLI picks. On OpenCode the stops are Default (no
    /// variant: the model's own default) and then the model's variants.
    /// </summary>
    public double EffortPosition
    {
        get => _effortPosition;
        set
        {
            if (SetProperty(ref _effortPosition, value))
            {
                var id = _effortStops[Math.Clamp((int)Math.Round(value), 0, _effortStops.Count - 1)].Id;
                if (id != Effort)
                {
                    SelectEffortCommand.Execute(id);
                }
            }
        }
    }

    private double _effortPosition;

    public void SnapEffort() => EffortPosition = Math.Round(EffortPosition);

    private IReadOnlyList<EffortOption> _effortStops = Catalog.EffortLevels;

    /// <summary>The effort slider's stops, left to right: Claude's five levels, or Default and the OpenCode model's variants.</summary>
    public IReadOnlyList<EffortOption> EffortStops => _effortStops;

    /// <summary>The slider's last stop.</summary>
    public double EffortMaximum => Math.Max(1, _effortStops.Count - 1);

    /// <summary>There is an effort to choose: always on Claude Code; on OpenCode when the model has variants.</summary>
    public bool HasEffortLevels => _effortStops.Count > 1;

    public string EffortToolTip => Backend switch
    {
        AgentBackends.OpenCode => "Effort (this model's variants in OpenCode)",
        AgentBackends.Codex => "Reasoning effort (this model's levels in Codex)",
        AgentBackends.Antigravity => "Antigravity thinking level",
        _ => "Effort (Low to Max)",
    };

    /// <summary>The stops follow the agent and, on OpenCode and Codex, the model; the thumb goes to the current effort among them.</summary>
    private void RefreshEffortStops()
    {
        IReadOnlyList<EffortOption> stops = Backend switch
        {
            AgentBackends.OpenCode => [Catalog.Efforts[0], .. (OpenCodeCatalog.Find(Model)?.Variants ?? []).Select(v => new EffortOption(v, Catalog.EffortName(v)))],
            AgentBackends.Codex => [Catalog.Efforts[0], .. (CodexCatalog.Find(Model)?.Efforts ?? []).Select(v => new EffortOption(v, Catalog.EffortName(v)))],
            AgentBackends.Antigravity => Catalog.AntigravityEfforts(Model),
            _ => Catalog.EffortLevels,
        };
        if (stops.Select(s => s.Id).SequenceEqual(_effortStops.Select(s => s.Id)))
        {
            return;
        }

        _effortStops = stops;
        OnPropertyChanged(nameof(EffortStops));
        OnPropertyChanged(nameof(EffortMaximum));
        OnPropertyChanged(nameof(HasEffortLevels));
        OnPropertyChanged(nameof(ShowMenuEffort));
        OnPropertyChanged(nameof(EffortToolTip));
        _effortPosition = EffortIndex(Effort);
        OnPropertyChanged(nameof(EffortPosition));
    }

    private double EffortIndex(string? id)
    {
        var ids = _effortStops.Select(e => e.Id).ToList();
        var index = ids.IndexOf(id ?? "");
        return index >= 0 ? index : Math.Max(0, ids.IndexOf("high"));
    }

    /// <summary>Recent folders for the new-session card (up to five).</summary>
    public ObservableCollection<MenuOption> CardFolders { get; } = [];

    /// <summary>The new-session page's project cards: the latest folders with their git state.</summary>
    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    /// <summary>The first three projects, shown as larger cards with recent commits.</summary>
    public ObservableCollection<ProjectViewModel> TopProjects { get; } = [];

    /// <summary>The remaining projects after the first three, shown as compact tiles.</summary>
    public ObservableCollection<ProjectViewModel> MoreProjects { get; } = [];

    public bool HasProjects => Projects.Count > 0;

    public bool HasMoreProjects => MoreProjects.Count > 0;

    /// <summary>Recent folders for the folder menu, filtered by <see cref="FolderFilter"/>.</summary>
    public ObservableCollection<MenuOption> MenuFolders { get; } = [];

    public bool HasCardFolders => CardFolders.Count > 0;

    [ObservableProperty]
    public partial string FolderFilter { get; set; } = "";

    public bool IsNoFolder => Folder is null;

    partial void OnModelChanged(string value)
    {
        SyncOptions();
        FillChips();
        RefreshEffortStops();
        RefreshContextWindow();
    }

    partial void OnPermissionModeChanged(string value) => SyncOptions();

    partial void OnEffortChanged(string value)
    {
        SyncOptions();

        // Changed elsewhere (settings, a restored session): move the thumb, unless a drag already points there.
        var index = EffortIndex(value);
        if (Math.Round(_effortPosition) != index || string.IsNullOrEmpty(value))
        {
            _effortPosition = index;
            OnPropertyChanged(nameof(EffortPosition));
        }
    }

    partial void OnFolderChanged(string? value)
    {
        OnPropertyChanged(nameof(IsNoFolder));
        SyncFolderSelection();
        Files.SetFolder(value);
        if (value is null)
        {
            IsFilesView = false;
        }

        if (IsNew)
        {
            WorktreeFrom = null;
        }

        WorkFolder = null;
        _ = RefreshGitAsync();

        if (_main.IsSidePanelOpen)
        {
            RefreshPanel();
        }
    }

    partial void OnFolderFilterChanged(string value) => RefreshFolders();

    private void SyncOptions()
    {
        foreach (var o in ModelOptions)
        {
            // Claude's ids may carry a suffix ("[1m]", a date); OpenCode's must match whole ("opus-5" is not "opus-5-5").
            o.IsSelected = string.Equals(o.Id, Model, StringComparison.OrdinalIgnoreCase)
                || (IsClaudeCode && (Model?.StartsWith(o.Id, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        // Whole ids, or with "[1m]": "claude-opus-5" must not light up for "claude-opus-5-5".
        foreach (var o in OtherModelOptions)
        {
            o.IsSelected = string.Equals(o.Id, Model, StringComparison.OrdinalIgnoreCase)
                || (Model?.StartsWith(o.Id + "[", StringComparison.OrdinalIgnoreCase) ?? false);
        }

        foreach (var o in ModeOptions)
        {
            o.IsSelected = o.Id == PermissionMode;
        }
    }

    /// <summary>Rebuilds the folder lists from the app's recent folders.</summary>
    public void RefreshFolders()
    {
        var all = _main.RecentFolders.Where(f => !IsRemoved(f)).ToList();
        Fill(CardFolders, all.Take(5));
        var query = FolderFilter.Trim();
        Fill(MenuFolders, (query.Length == 0 ? all : all.Where(f => f.Contains(query, StringComparison.OrdinalIgnoreCase))).Take(10));
        if (IsNew)
        {
            RefreshProjects(all);
        }

        SyncFolderSelection();
        OnPropertyChanged(nameof(HasCardFolders));

        static void Fill(ObservableCollection<MenuOption> target, IEnumerable<string> folders)
        {
            target.Clear();
            foreach (var f in folders)
            {
                target.Add(new MenuOption(f, Format.FolderName(f), toolTip: f));
            }
        }
    }

    private void SyncFolderSelection()
    {
        foreach (var o in CardFolders.Concat(MenuFolders))
        {
            o.IsSelected = IsFolder(o.Id);
        }

        foreach (var p in Projects)
        {
            p.IsSelected = IsFolder(p.Path);
        }
    }

    private bool IsFolder(string path) =>
        Folder is not null && string.Equals(path.TrimEnd('\\', '/'), Folder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Pins a project card to the top of the new-session page, or unpins it.</summary>
    public void TogglePin(ProjectViewModel project)
    {
        var pinned = _main.Settings.PinnedFolders;
        var key = project.Path.TrimEnd('\\', '/');
        if (pinned.RemoveAll(f => string.Equals(f.TrimEnd('\\', '/'), key, StringComparison.OrdinalIgnoreCase)) == 0)
        {
            pinned.Add(project.Path);
        }

        _main.SaveSettings();
        RefreshFolders();
    }

    /// <summary>
    /// Takes a project off the new-session page (and the folder menu), unpinning it; it comes back with the next
    /// session there.
    /// </summary>
    public void RemoveProject(ProjectViewModel project)
    {
        var settings = _main.Settings;
        var key = project.Path.TrimEnd('\\', '/');
        bool Same(string f) => string.Equals(f.TrimEnd('\\', '/'), key, StringComparison.OrdinalIgnoreCase);
        settings.PinnedFolders.RemoveAll(Same);
        settings.RecentFolders.RemoveAll(Same);
        foreach (var stale in settings.RemovedFolders.Keys.Where(f => Same(f) || !IsRemoved(f)).ToList())
        {
            settings.RemovedFolders.Remove(stale);
        }

        settings.RemovedFolders[project.Path] = DateTime.UtcNow;
        _main.SaveSettings();
        RefreshFolders();
    }

    /// <summary>Removed from the page, and no session there since.</summary>
    private bool IsRemoved(string folder)
    {
        var key = folder.TrimEnd('\\', '/');
        foreach (var (f, at) in _main.Settings.RemovedFolders)
        {
            if (string.Equals(f.TrimEnd('\\', '/'), key, StringComparison.OrdinalIgnoreCase))
            {
                return !(_main.LastActivityIn(folder) > at) && Directory.Exists(folder);
            }
        }

        return false;
    }

    /// <summary>
    /// The project cards (shared with the app, so their git state is kept), refreshed: the pinned folders first,
    /// then the latest ones up to six cards in all.
    /// </summary>
    private void RefreshProjects(IReadOnlyList<string> folders)
    {
        var pinned = _main.Settings.PinnedFolders.Where(Directory.Exists).ToList();
        bool IsPinned(string f) => pinned.Any(p => string.Equals(p.TrimEnd('\\', '/'), f.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        var recent = folders.Where(f => !IsPinned(f)).Take(Math.Max(0, 12 - pinned.Count));
        var wanted = pinned.Concat(recent).Take(12).Select(_main.ProjectFor).ToList();
        foreach (var p in wanted)
        {
            p.IsPinned = IsPinned(p.Path);
        }

        if (!wanted.SequenceEqual(Projects))
        {
            Projects.Clear();
            TopProjects.Clear();
            MoreProjects.Clear();
            for (var i = 0; i < wanted.Count; i++)
            {
                var p = wanted[i];
                Projects.Add(p);
                if (i < 3)
                {
                    TopProjects.Add(p);
                }
                else
                {
                    MoreProjects.Add(p);
                }
            }

            OnPropertyChanged(nameof(HasProjects));
            OnPropertyChanged(nameof(HasMoreProjects));
        }

        foreach (var p in Projects)
        {
            p.LastSessionText = _main.LastActivityIn(p.Path) is { } last ? "Last session " + Format.Ago(last) : "";
            _ = p.LoadAsync();
        }
    }

    // ------------------------------------------------------------------ subagents

    /// <summary>The session's subagents (Agent / Task calls), newest first: the side panel lists them.</summary>
    public ObservableCollection<SubagentViewModel> Subagents { get; } = [];

    /// <summary>
    /// The ended ones, the latest to end first: the side panel's finished card.
    /// </summary>
    public ObservableCollection<SubagentViewModel> FinishedSubagents { get; } = [];

    private readonly Dictionary<string, SubagentViewModel> _subagentById = new(StringComparer.Ordinal);
    private DispatcherTimer? _subagentTimer;

    /// <summary>The subagent whose conversation is open over the transcript.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOpenSubagent))]
    public partial SubagentViewModel? OpenSubagent { get; set; }

    public bool HasOpenSubagent => OpenSubagent is not null;

    /// <summary>A subagent is at work (a background one maybe after the turn): the sidebar row's subagent mark.</summary>
    public bool HasRunningSubagents => Subagents.Any(a => a.IsRunning);

    /// <summary>
    /// A subagent has ended: the side panel's finished card shows.
    /// </summary>
    public bool HasFinishedSubagents => FinishedSubagents.Count > 0;

    private void OnSubagentsRunningChanged()
    {
        OnPropertyChanged(nameof(HasRunningSubagents));
        OnPropertyChanged(nameof(HasFinishedSubagents));
        UpdateAwaiting();
    }

    private void StartSubagent(string toolUseId, System.Text.Json.JsonElement input, bool reportsLaunchOnly)
    {
        var agent = _subagentById.TryGetValue(toolUseId, out var known) ? known : AddSubagent(toolUseId);
        agent.SetInput(input);
        agent.ReportsLaunchOnly = reportsLaunchOnly;
        StartSubagentTimer();
    }

    /// <summary>
    /// Updates a child agent whose lifecycle is reported separately from its launch call.
    /// </summary>
    private void ApplySubagentState(SubagentStateEvent state)
    {
        // Codex's carry the child's id; Antigravity's the call that launched it.
        var key = _subagentById.ContainsKey(state.AgentId) ? state.AgentId : $"subagent:{state.AgentId}";
        var agent = _subagentById.TryGetValue(key, out var known) ? known : AddSubagent(key);
        if (!string.IsNullOrWhiteSpace(state.Prompt))
        {
            agent.Prompt = state.Prompt;
            agent.Description = ToolText.FirstLine(state.Prompt);
        }

        agent.SetModel(state.Model);
        if (state.Status == "running")
        {
            if (!agent.IsRunning) agent.Resume(state.Prompt);

            agent.MarkBackground();
            UnlistFinished(agent);
            StartSubagentTimer();
        }
        else
        {
            agent.Finish(state.Status == "failed", state.Message, stopped: state.Status == "stopped", unreported: state.Status == "unreported");
        }

        ContentChanged?.Invoke();
    }

    /// <summary>A new row for a subagent, by the call that started it: the transcript and the side panel list it.</summary>
    private SubagentViewModel AddSubagent(string toolUseId)
    {
        var agent = new SubagentViewModel(toolUseId, Folder);
        _subagentById[toolUseId] = agent;
        Subagents.Insert(0, agent);
        agent.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(SubagentViewModel.IsRunning)) return;

            if (!agent.IsRunning) ListFinished(FinishedSubagents, agent, () => agent.IsListedFinished = true);
            OnSubagentsRunningChanged();
        };

        OnSubagentsRunningChanged();
        ContentChanged?.Invoke(); // Its row appears below the transcript.
        return agent;
    }

    /// <summary>
    /// Durations tick once a second, only while one runs.
    /// </summary>
    private void StartSubagentTimer()
    {
        _subagentTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickSubagents());
        _subagentTimer.Start();
    }

    /// <summary>
    /// A SendMessage call woke a stopped or finished subagent: the CLI starts its task again under that call's id, while its
    /// events still name its Agent call as their parent. Its row runs again; without one (its Agent call came before this
    /// process, so the app never saw it) a new row takes the first subagent events whose parent the app doesn't know.
    /// </summary>
    private void ResumeSubagent(string toolUseId, TaskStartedEvent started)
    {
        var agent = Subagents.FirstOrDefault(a => a.TaskId == started.TaskId);
        if (agent is null)
        {
            agent = AddSubagent(toolUseId);
            agent.SetTask(started.TaskId, started.Description, started.AgentType);
        }

        _subagentById[toolUseId] = agent;
        agent.Resume(started.Prompt);
        UnlistFinished(agent);
        StartSubagentTimer();
        ContentChanged?.Invoke();
    }

    /// <summary>
    /// A resumed subagent leaves the finished card: its row there folds away, then goes unless it ended again meanwhile.
    /// </summary>
    private void UnlistFinished(SubagentViewModel agent)
    {
        if (!FinishedSubagents.Contains(agent)) return;

        agent.IsListedFinished = false;
        DispatcherTimer.RunOnce(() => RemoveIfRunning(agent), TimeSpan.FromMilliseconds(300));
    }

    private void RemoveIfRunning(SubagentViewModel agent)
    {
        if (!agent.IsRunning) return;

        FinishedSubagents.Remove(agent);
        OnSubagentsRunningChanged();
    }

    /// <summary>
    /// The subagent whose Agent call is <paramref name="parent"/>. A resumed one whose Agent call the app never saw takes the
    /// first unknown parent, once only one such row waits for it.
    /// </summary>
    private SubagentViewModel? SubagentOf(string parent)
    {
        if (_subagentById.TryGetValue(parent, out var agent)) return agent;

        var waiting = Subagents.Where(a => a.IsRunning && a.AwaitsParent).ToList();
        if (waiting.Count != 1) return null;

        agent = waiting[0];
        agent.AwaitsParent = false;
        _subagentById[parent] = agent;
        return agent;
    }

    private void TickSubagents()
    {
        var running = false;
        foreach (var agent in Subagents.Where(a => a.IsRunning))
        {
            agent.Tick();
            running = true;
        }

        if (!running)
        {
            _subagentTimer?.Stop();
        }
    }

    /// <summary>The CLI's events from inside a subagent (they carry its Agent call's id as their parent).</summary>
    private bool HandleSubagentEvent(AgentEvent e)
    {
        switch (e)
        {
            case AssistantMessageStartedEvent { ParentToolUseId: { } parent } m when SubagentOf(parent) is { } agent:
                agent.SetModel(m.Model);
                return true;
            case TextDeltaEvent { ParentToolUseId: { } parent } t when SubagentOf(parent) is { } agent:
                agent.AppendText(t.MessageId, t.Index, t.Text);
                return true;
            case BlockCompletedEvent { ParentToolUseId: { } parent, Kind: AgentBlockKind.Text } c when SubagentOf(parent) is { } agent:
                agent.CompleteText(c.MessageId, c.Index, c.Text);
                return true;
            case ThinkingDeltaEvent { ParentToolUseId: { } parent } t when SubagentOf(parent) is { } agent:
                agent.AppendThinking(t.MessageId, t.Index, t.Text);
                return true;
            case BlockCompletedEvent { ParentToolUseId: { } parent, Kind: AgentBlockKind.Thinking } c when SubagentOf(parent) is { } agent:
                agent.CompleteThinking(c.MessageId, c.Index, c.Text);
                return true;
            case ToolCallEvent { ParentToolUseId: { } parent } call when SubagentOf(parent) is { } agent:
                agent.AddCall(call.ToolUseId, call.Name, call.Input);
                return true;
            case ToolResultEvent { ParentToolUseId: { } parent } r when SubagentOf(parent) is { } agent:
                agent.CompleteCall(r.ToolUseId, r.IsError, r.Text);
                return true;
            default:
                return false;
        }
    }

    private void FinishSubagents(bool includingBackground)
    {
        // One whose agent reports only its launch ends with the process, unfinished as far as anyone knows.
        foreach (var agent in Subagents.Where(a => a.IsRunning && (includingBackground || !a.IsBackground)))
        {
            agent.Finish(failed: false, result: null, stopped: agent.ReportsLaunchOnly);
        }
    }

    /// <summary>
    /// Whether a subagent call's result says it went on in the background (Claude Code's async launch).
    /// </summary>
    private static bool IsAsyncLaunch(string result) => result.TrimStart().StartsWith("Async agent launched", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ workflows

    /// <summary>The session's workflow runs (Workflow calls), newest first: the side panel lists them.</summary>
    public ObservableCollection<WorkflowRunItem> Workflows { get; } = [];

    public bool HasWorkflows => Workflows.Count > 0;

    /// <summary>A workflow runs: the spinner on the sidebar row.</summary>
    public bool HasRunningWorkflows => Workflows.Any(w => w.IsRunning);

    private readonly Dictionary<string, WorkflowRunItem> _workflowByCall = new(StringComparer.Ordinal);
    private DispatcherTimer? _workflowTimer;

    /// <summary>The card for a Workflow call, made (and placed after its call) the first time it is asked for.</summary>
    private WorkflowRunItem WorkflowFor(string toolUseId)
    {
        if (_workflowByCall.TryGetValue(toolUseId, out var run))
        {
            return run;
        }

        run = new WorkflowRunItem(toolUseId);
        _workflowByCall[toolUseId] = run;
        if (_calls.TryGetValue(toolUseId, out var call))
        {
            run.SetInput(call.Input);
        }

        CloseGroup();
        Items.Add(run);
        Workflows.Insert(0, run);
        OnPropertyChanged(nameof(HasWorkflows));
        run.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(WorkflowRunItem.IsRunning))
            {
                OnWorkflowsRunningChanged();
            }
        };
        OnWorkflowsRunningChanged();
        ContentChanged?.Invoke();
        return run;
    }

    private WorkflowRunItem? WorkflowOf(string? taskId, string? toolUseId) =>
        toolUseId is not null && _workflowByCall.TryGetValue(toolUseId, out var byCall) ? byCall
        : taskId is not null ? Workflows.FirstOrDefault(w => w.TaskId == taskId) : null;

    private void OnWorkflowsRunningChanged()
    {
        OnPropertyChanged(nameof(HasRunningWorkflows));
        UpdateAwaiting();

        // Elapsed times tick once a second, only while one runs.
        if (HasRunningWorkflows)
        {
            _workflowTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickWorkflows());
            _workflowTimer.Start();
        }
    }

    private void TickWorkflows()
    {
        var running = false;
        foreach (var run in Workflows.Where(w => w.IsRunning))
        {
            run.Tick();
            running = true;
        }

        if (!running)
        {
            _workflowTimer?.Stop();
        }
    }

    /// <summary>A run ended: its result is in the file the CLI writes as it ends (maybe a moment after saying so).</summary>
    private async Task FinishWorkflowAsync(WorkflowRunItem run, string? status)
    {
        run.Finish(status);
        for (var attempt = 0; attempt < 5 && !run.HasResult; attempt++)
        {
            if (await run.LoadRunFileAsync())
            {
                return;
            }

            await Task.Delay(400 * (attempt + 1));
        }
    }

    /// <summary>A reopened chat's runs: finished ones from their files; one without a file was stopped with its process.</summary>
    private async Task LoadWorkflowRunsAsync(IEnumerable<WorkflowRunItem> runs, bool live)
    {
        foreach (var run in runs.Where(r => r.IsRunning).ToList())
        {
            if (!await run.LoadRunFileAsync() && !live)
            {
                run.Finish("stopped");
            }
        }
    }

    /// <summary>The view brings a transcript item into view (the side panel's "open" of a workflow run).</summary>
    public event Action<TranscriptItem>? RevealRequested;

    /// <summary>Text was added to the composer for the user to go on from: the view focuses it, the caret at the end.</summary>
    public event Action? ComposerEndRequested;

    [RelayCommand]
    private void OpenWorkflow(WorkflowRunItem run)
    {
        run.IsExpanded = true;
        RevealRequested?.Invoke(run);
    }

    /// <summary>Stops a running workflow; its card shows it stopped once the CLI says it ended.</summary>
    [RelayCommand]
    private async Task StopWorkflowAsync(WorkflowRunItem run)
    {
        if (!run.IsRunning || run.TaskId is not { } taskId)
        {
            return;
        }

        if (_backend is not { IsProcessRunning: true } backend || !await backend.StopTaskAsync(taskId))
        {
            Items.Add(new ErrorItem($"Couldn't stop the workflow \"{run.Name}\"."));
            ContentChanged?.Invoke();
        }
    }

    private void FinishWorkflows()
    {
        foreach (var run in Workflows.Where(w => w.IsRunning).ToList())
        {
            _ = FinishWorkflowAsync(run, "stopped");
        }
    }

    // ------------------------------------------------------------------ background tasks

    /// <summary>Commands reported by the agent, newest first: the side panel lists them.</summary>
    public ObservableCollection<BackgroundTaskViewModel> BackgroundTasks { get; } = [];

    /// <summary>
    /// The ended ones, the latest to end first: the side panel's finished card.
    /// </summary>
    public ObservableCollection<BackgroundTaskViewModel> FinishedBackgroundTasks { get; } = [];

    /// <summary>
    /// A background command runs: the side panel's card of running ones shows.
    /// </summary>
    public bool HasRunningBackgroundTasks => BackgroundTasks.Any(t => t.IsRunning);

    /// <summary>
    /// A background command has ended: the side panel's finished card shows.
    /// </summary>
    public bool HasFinishedBackgroundTasks => FinishedBackgroundTasks.Count > 0;

    /// <summary>Clears the finished commands history from the side panel.</summary>
    [RelayCommand]
    private void ClearFinishedBackgroundTasks()
    {
        foreach (var task in FinishedBackgroundTasks)
        {
            task.IsListedFinished = false;
            BackgroundTasks.Remove(task);
            _backgroundTaskById.Remove(task.ToolUseId);
        }

        FinishedBackgroundTasks.Clear();
        OnPropertyChanged(nameof(HasFinishedBackgroundTasks));
    }

    private static readonly TimeSpan ForegroundCommandRevealDelay = TimeSpan.FromSeconds(1.5);
    private readonly Dictionary<string, BackgroundTaskViewModel> _backgroundTaskById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _activeTimers = new(StringComparer.Ordinal);
    private DispatcherTimer? _backgroundTaskTimer;

    private void StartBackgroundTask(string toolUseId, string toolName, System.Text.Json.JsonElement input, bool isForeground = false, string? taskId = null)
    {
        if (_backgroundTaskById.ContainsKey(toolUseId))
        {
            return;
        }

        var task = new BackgroundTaskViewModel(toolUseId, toolName, input, isForeground)
        {
            TaskId = string.IsNullOrEmpty(taskId) ? null : taskId,
        };
        _backgroundTaskById[toolUseId] = task;
        if (!isForeground)
        {
            BackgroundTasks.Insert(0, task);
        }

        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BackgroundTaskViewModel.IsRunning))
            {
                if (!task.IsRunning)
                {
                    if (task.IsForeground)
                    {
                        // Foreground commands are shown only while running long enough to matter, never spammed into Finished commands.
                        BackgroundTasks.Remove(task);
                        _backgroundTaskById.Remove(task.ToolUseId);
                    }
                    else
                    {
                        if (!BackgroundTasks.Contains(task))
                        {
                            BackgroundTasks.Insert(0, task);
                        }

                        ListFinished(FinishedBackgroundTasks, task, () => task.IsListedFinished = true);
                    }
                }

                OnBackgroundTasksRunningChanged();
            }
        };
        OnBackgroundTasksRunningChanged();

        // Durations tick once a second, only while one runs.
        _backgroundTaskTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => TickBackgroundTasks());
        _backgroundTaskTimer.Start();
    }

    /// <summary>
    /// Puts an ended subagent or command at the top of its finished list. Its row there unfolds once laid out: shown after
    /// the layout that makes it, as at once it would pop in.
    /// </summary>
    private static void ListFinished<T>(ObservableCollection<T> list, T item, Action show)
    {
        // One that ended, was resumed and ended again goes back to the top.
        if (list.IndexOf(item) is var at && at >= 0)
        {
            list.Move(at, 0);
        }
        else
        {
            list.Insert(0, item);
        }


        Dispatcher.UIThread.Post(show, DispatcherPriority.Background);
    }

    private void OnBackgroundTasksRunningChanged()
    {
        OnPropertyChanged(nameof(HasRunningBackgroundTasks));
        OnPropertyChanged(nameof(HasFinishedBackgroundTasks));
        UpdateAwaiting();
    }

    private void TickBackgroundTasks()
    {
        var now = DateTime.UtcNow;
        var running = false;
        var revealed = false;
        foreach (var task in _backgroundTaskById.Values.Where(t => t.IsRunning))
        {
            task.Tick();
            running = true;
            if (task.IsForeground && now - task.StartedUtc >= ForegroundCommandRevealDelay && !BackgroundTasks.Contains(task))
            {
                BackgroundTasks.Insert(0, task);
                revealed = true;
            }
        }

        if (revealed)
        {
            OnBackgroundTasksRunningChanged();
        }

        if (!running)
        {
            _backgroundTaskTimer?.Stop();
        }
    }

    /// <summary>Tasks whose end the transcript already noted: a CLI may report one both as a system line and a prompt.</summary>
    private readonly HashSet<string> _notedTasks = new(StringComparer.Ordinal);

    /// <summary>
    /// A background task ended: the transcript notes it, and a background subagent (by its Agent call's id) or a
    /// background command (by its call's id, or the task id its call returned) shows it ended.
    /// </summary>
    private void FinishTask(string? toolUseId, string? taskId, string? status, string summary, string? report = null)
    {
        // A workflow's card says how it ended: no notice under it.
        if (WorkflowOf(taskId, toolUseId) is { } run)
        {
            if (run.IsRunning)
            {
                _ = FinishWorkflowAsync(run, status);
            }

            return;
        }

        if (toolUseId is not null && _activeTimers.Remove(toolUseId))
        {
            UpdateAwaiting();
            return;
        }

        if (_notedTasks.Add(taskId ?? toolUseId ?? summary))
        {
            Items.Add(new NoticeItem(summary));
        }

        var stopped = status is "killed" or "stopped";
        if (toolUseId is not null && _subagentById.TryGetValue(toolUseId, out var agent))
        {
            agent.Finish(failed: status == "failed", result: report, stopped);
            return;
        }

        BackgroundTaskOf(toolUseId, taskId)?.Finish(failed: status == "failed", summary, stopped);
    }

    /// <summary>A background command, by its call's id or the task id its call returned.</summary>
    private BackgroundTaskViewModel? BackgroundTaskOf(string? toolUseId, string? taskId) =>
        toolUseId is not null && _backgroundTaskById.TryGetValue(toolUseId, out var byCall) ? byCall
            : taskId is not null ? BackgroundTasks.FirstOrDefault(t => t.TaskId == taskId) : null;

    /// <summary>A task started for a subagent's or a background command's call: its id is what Stop takes.</summary>
    private void NoteTaskStarted(TaskStartedEvent started)
    {
        if (started.ToolUseId is not { } call)
        {
            return;
        }

        if (IsClaudeCode && started.TaskType == "local_bash" && !started.IsBackground && _calls.TryGetValue(call, out var running) && running.IsRunning)
        {
            _foregroundShells.Add(call);
            _ = BackgroundForWaitingPromptAsync();
        }

        if (started.TaskType == "timer")
        {
            _activeTimers[call] = started.Description is { Length: > 0 } d ? d : "timer";
            UpdateAwaiting();
            return;
        }

        if (_subagentById.TryGetValue(call, out var agent))
        {
            agent.TaskId = string.IsNullOrEmpty(started.TaskId) ? null : started.TaskId;
        }
        else if (_backgroundTaskById.TryGetValue(call, out var task))
        {
            if (started.IsBackground)
            {
                task.MarkBackground(started.TaskId, completesOnResult: task.IsForeground || !IsClaudeCode);
                if (!BackgroundTasks.Contains(task))
                {
                    BackgroundTasks.Insert(0, task);
                }

                OnBackgroundTasksRunningChanged();
            }
            else if (!string.IsNullOrEmpty(started.TaskId))
            {
                task.TaskId = started.TaskId;
            }
        }
        else if (started.IsBackground && started.TaskType is "local_bash" or "monitor"
            && _calls.TryGetValue(call, out var toolCall) && toolCall.IsRunning)
        {
            StartBackgroundTask(call, toolCall.Name, toolCall.Input, isForeground: false, taskId: started.TaskId);
            if (_backgroundTaskById.TryGetValue(call, out var created))
            {
                created.MarkBackground(started.TaskId, completesOnResult: !IsClaudeCode);
            }
        }
        else if (started.TaskType == "local_agent")
        {
            ResumeSubagent(call, started);
        }
    }

    /// <summary>Stops a running subagent; its row shows it stopped once the CLI says it ended.</summary>
    [RelayCommand]
    private async Task StopSubagentAsync(SubagentViewModel agent)
    {
        if (!agent.CanStop)
        {
            return;
        }

        agent.StopRequested = true;
        await StopTaskOrSayAsync(agent.TaskId!, $"Couldn't stop the agent \"{agent.Description}\".", () => agent.StopRequested = false);
    }

    /// <summary>Stops a running background command; its row shows it stopped once the CLI says it ended.</summary>
    [RelayCommand]
    private async Task StopBackgroundTaskAsync(BackgroundTaskViewModel task)
    {
        if (!task.CanStop)
        {
            return;
        }

        task.StopRequested = true;
        await StopTaskOrSayAsync(task.TaskId!, $"Couldn't stop \"{task.Description}\".", () => task.StopRequested = false);
    }

    private async Task StopTaskOrSayAsync(string taskId, string failure, Action undo)
    {
        if (_backend is { IsProcessRunning: true } backend && await backend.StopTaskAsync(taskId))
        {
            return;
        }

        undo();
        Items.Add(new ErrorItem(failure));
        ContentChanged?.Invoke();
    }

    /// <summary>
    /// The CLI's live <c>task_notification</c> line. For a background subagent its summary is the agent's whole report:
    /// that goes on the agent's card, and the transcript names the agent instead, as the saved transcript's notice does.
    /// </summary>
    private void FinishNotifiedTask(TaskNotificationEvent ended)
    {
        if (ended.ToolUseId is { } toolUseId && _subagentById.TryGetValue(toolUseId, out var agent))
        {
            var ending = ended.Status switch
            {
                "failed" => "failed",
                "stopped" or "killed" => "was stopped",
                _ => "finished",
            };

            FinishTask(toolUseId, ended.TaskId, ended.Status, $"Agent \"{agent.Description}\" {ending}", ended.Summary);
            return;
        }

        // An interim Monitor event wakes the model while the watch stays armed; terminal notifications carry a status
        // (or arrive as a replayed <task-notification> whose <event> begins with "[Monitor expired").
        if (ended.Status is null && ended.Summary is { } monitorSummary
            && monitorSummary.StartsWith("Monitor event:", StringComparison.Ordinal)
            && BackgroundTaskOf(ended.ToolUseId, ended.TaskId) is { ToolName: "Monitor", IsRunning: true })
        {
            return;
        }

        // A killed command's summary is only its description.
        var summary = ended.Status is "killed" or "stopped" && BackgroundTaskOf(ended.ToolUseId, ended.TaskId) is { } command
            ? $"{(command.ToolName == "Monitor" ? "Monitor" : "Background command")} \"{command.Description}\" was stopped"
            : ended.Summary ?? "Background task finished";
        FinishTask(ended.ToolUseId, ended.TaskId, ended.Status, summary);
    }

    /// <summary>
    /// A subagent the turn waited on ended. Run by its own Agent call, it ends with that call's result (which carries its
    /// report); started otherwise (by a skill such as /code-review, or resumed by a message) nothing else ends it, so it
    /// ends here, or it would show as running for good.
    /// </summary>
    private void FinishUncalledSubagent(ForegroundTaskEndedEvent ended)
    {
        if (BackgroundTaskOf(ended.ToolUseId, ended.TaskId) is { IsRunning: true } command)
        {
            command.Finish(failed: ended.Status == "failed", null, stopped: ended.Status is "killed" or "stopped");
        }

        if (ended.ToolUseId is not { } call || !_subagentById.TryGetValue(call, out var agent)) return;
        if (!agent.IsRunning || (agent.HasAgentCall && agent.ToolUseId == call)) return;

        agent.Finish(failed: ended.Status == "failed", result: null, stopped: ended.Status is "killed" or "stopped");
        ContentChanged?.Invoke();
    }

    /// <summary>The process went, and its background commands with it.</summary>
    private void FinishBackgroundTasks()
    {
        foreach (var task in _backgroundTaskById.Values.Where(t => t.IsRunning).ToList())
        {
            task.Finish(failed: false, $"Stopped with {BackendName}");
        }
    }

    // ------------------------------------------------------------------ side panel

    /// <summary>The folder's project section in the side panel (null without a folder).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject))]
    public partial ProjectViewModel? Project { get; set; }

    public bool HasProject => Project is not null;

    /// <summary>The MCP servers: configured ones until the CLI starts, then as it reports them.</summary>
    public ObservableCollection<ConnectorRow> Connectors { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoConnectors))]
    public partial bool HasConnectors { get; set; }

    private bool _connectorsFromCli;

    public string ContextPercentText => ContextTokens > 0 ? $"{ContextFraction:P0} used" : "Empty";

    public string ContextAmountText => $"{Format.Tokens(ContextTokens)} / {Format.Tokens(ContextWindowSize)}";

    /// <summary>Reloads what the side panel shows: the project's git state and the configured MCP servers.</summary>
    public void RefreshPanel(bool refresh = false)
    {
        Project = Folder is { } folder ? _main.ProjectFor(folder) : null;
        if (Project is { } project)
        {
            _ = project.LoadAsync(refresh);
        }

        if (!_connectorsFromCli)
        {
            _ = LoadConfiguredConnectorsAsync();
        }
    }

    private async Task LoadConfiguredConnectorsAsync()
    {
        var folder = Folder;
        IsLoadingConnectors = Connectors.Count == 0;
        var servers = await McpServers.ConfiguredAsync(folder);
        if (!_connectorsFromCli && folder == Folder)
        {
            SetConnectors(servers);
        }
    }

    /// <summary>The MCP card has nothing to show yet: its placeholder rows stand in for "None configured".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoConnectors))]
    public partial bool IsLoadingConnectors { get; set; }

    public bool ShowNoConnectors => !HasConnectors && !IsLoadingConnectors;

    private void SetConnectors(IEnumerable<McpServerInfo> servers)
    {
        Connectors.Clear();
        foreach (var s in servers)
        {
            Connectors.Add(new ConnectorRow(s));
        }

        HasConnectors = Connectors.Count > 0;
        IsLoadingConnectors = false;
    }

    // ------------------------------------------------------------------ composer

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerText))]
    [NotifyPropertyChangedFor(nameof(ShowSendButton))]
    [NotifyPropertyChangedFor(nameof(SendToolTip))]
    public partial string ComposerText { get; set; } = "";

    public bool HasComposerText => !string.IsNullOrWhiteSpace(ComposerText);

    /// <summary>Something to send: while a turn runs, sending queues it.</summary>
    public bool ShowSendButton => HasComposerText || HasAttachments;

    public string SendToolTip => !IsTurnRunning ? "Send (Enter)"
        : CanSteer ? $"Send (Enter): {AgentName} reads it at its next step · {CtrlSendHint}"
        : CtrlEnterQueues ? $"Queue (Enter or Ctrl+Enter): sent when {AgentName} is done"
        : $"Queue (Enter): sent when {AgentName} is done · Ctrl+Enter or Ctrl+click sends now";

    /// <summary>
    /// What Ctrl+Enter does while the agent works (Settings › Ctrl+Enter queues a message): queue the prompt, or stop the agent
    /// and send it.
    /// </summary>
    public bool CtrlEnterQueues => _main.Settings.CtrlEnterQueues;

    /// <summary>The Send tooltip's words for Ctrl+Enter while the agent can be steered.</summary>
    private string CtrlSendHint => CtrlEnterQueues
        ? $"Ctrl+Enter or Ctrl+click queues it until {AgentName} is done"
        : $"Ctrl+Enter or Ctrl+click stops {AgentName} and sends it";

    /// <summary>The agent as the composer's hints name it.</summary>
    private string AgentName => IsCodex ? "Codex" : IsAntigravity ? "Antigravity" : IsClaudeCode ? "Claude" : "the agent";

    /// <summary>
    /// Whether a prompt sent while the agent works goes straight into the running turn, as typed in its terminal: it reads it
    /// at its next step, without stopping (Claude Code, Codex, Antigravity; OpenCode queues it). Not for a session watched on
    /// another PC or one the Claude app drives.
    /// </summary>
    private bool CanSteer => (_backend is ISessionRuntime runtime ? runtime.SupportsSteering : _backend is ISteerableBackend)
        && IsTurnRunning && !IsPhoneSession && !IsRelayViewer
        && !_stopRequested && !_movingFolder && _pendingFolderMove is null;

    /// <summary>Whether Enter steers or queues changed (a Stop, a folder move): the hint and the Send tooltip say it again.</summary>
    private void RefreshSteerHints()
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(SendToolTip));
    }

    /// <summary>Set while Ctrl+Enter queues a prompt, which is then sent with the queue (Claude stopped) rather than steered in.</summary>
    private bool _queueOnly;

    /// <summary>Prompts sent into the running turn, by the uuid they went with: seen once the CLI says it took each in.</summary>
    private readonly Dictionary<string, UserMessageItem> _steered = new(StringComparer.Ordinal);

    /// <summary>
    /// Claude Code's commands running in the foreground that it tracks as tasks (long ones, some seconds in), by their call:
    /// what can be moved to the background so a prompt sent meanwhile is read now.
    /// </summary>
    private readonly HashSet<string> _foregroundShells = new(StringComparer.Ordinal);

    /// <summary>Commands this chat moved to the background, by their call: their call's result is their launch, not their end.</summary>
    private readonly HashSet<string> _movedShells = new(StringComparer.Ordinal);

    /// <summary>
    /// Prompts sent into this turn and not yet read, by uuid: what a running command is moved aside for. Only this turn's: one the
    /// CLI never confirms must not move every later command.
    /// </summary>
    private readonly HashSet<string> _waitingPrompts = new(StringComparer.Ordinal);

    /// <summary>
    /// A prompt sent into the turn waits to be read while a command runs in the foreground (Claude Code reads it only once the
    /// command's call returns): the command moves to the background, as Ctrl+B does, so the prompt is read now. The command
    /// keeps running, shown with the background commands, and Claude is told when it ends. One not yet movable (too new) moves
    /// as soon as Claude Code starts tracking it.
    /// </summary>
    private async Task BackgroundForWaitingPromptAsync()
    {
        if (_waitingPrompts.Count == 0 || _foregroundShells.Count == 0 || _backend is not ISessionRuntime { IsProcessRunning: true } runtime)
        {
            return;
        }

        foreach (var call in _foregroundShells.ToList())
        {
            try
            {
                if (await runtime.BackgroundTaskAsync(call))
                {
                    _foregroundShells.Remove(call);
                    _movedShells.Add(call);
                }
            }
            catch (Exception)
            {
                // It stays in the foreground: the prompt is read when it ends, as before.
            }
        }
    }

    /// <summary>What each steered prompt was (text, attachments, sender), to queue again if the process ends before taking it in.</summary>
    private readonly Dictionary<string, (string Text, IReadOnlyList<Attachment> Attachments, string? From)> _steeredInput = new(StringComparer.Ordinal);

    /// <summary>
    /// Ctrl+Enter (or Ctrl+click on Send) while Claude works: the prompt goes in the queue and the queue is sent at once
    /// (Claude is stopped), as "Send now" does; with Ctrl+Enter set to queue, it only goes in the queue. False when there is
    /// nothing to send, or no turn running (then it is a plain send).
    /// </summary>
    public bool SendNowFromComposer()
    {
        if (!IsTurnRunning) return false;

        var hasPrompt = !string.IsNullOrWhiteSpace(ComposerText) || Attachments.Count > 0;
        if (CtrlEnterQueues) return hasPrompt && QueueFromComposer();

        if (hasPrompt && !QueueFromComposer()) return false;
        if (Queued.Count == 0) return false;

        SendQueuedNowCommand.Execute(null);
        return true;
    }

    /// <summary>
    /// Puts the composer's prompt in the queue rather than steering it into the running turn. False when it can't be sent.
    /// </summary>
    private bool QueueFromComposer()
    {
        if (!SendCommand.CanExecute(null)) return false;

        _queueOnly = true; // SendAsync decides before its first await, so this covers it.
        try
        {
            SendCommand.Execute(null);
        }
        finally
        {
            _queueOnly = false;
        }

        return true;
    }

    partial void OnComposerTextChanged(string value)
    {
        UpdateCommandMenu();
        // Typing starts a prompt of your own; erased again, the suggestion comes back.
        if (value.Length > 0)
        {
            _shelvedSuggestion ??= Suggestion;
            Suggestion = null;
        }
        else if (_shelvedSuggestion is { } shelved)
        {
            _shelvedSuggestion = null;
            Suggestion = shelved;
        }
    }

    /// <summary>The suggestion while something is typed over it.</summary>
    private string? _shelvedSuggestion;

    /// <summary>The CLI's guess at the next prompt: ghost text in the empty composer, taken with Tab, → or a right-click.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    [NotifyPropertyChangedFor(nameof(HasSuggestion))]
    public partial string? Suggestion { get; set; }

    public bool HasSuggestion => !string.IsNullOrEmpty(Suggestion);

    /// <summary>Puts the suggestion in the composer to edit or send. False when there is none.</summary>
    public bool AcceptSuggestion()
    {
        if (Suggestion is not { Length: > 0 } text || ComposerText.Length > 0)
        {
            return false;
        }

        Suggestion = null;
        ComposerText = text;
        return true;
    }

    /// <summary>Thinking and tool lines are shown (the "Show activity" setting).</summary>
    public bool ShowActivity => _main.ShowActivity;

    public void OnShowActivityChanged() => OnPropertyChanged(nameof(ShowActivity));

    /// <summary>The usage ring is shown in the status row (a setting).</summary>
    public bool ShowUsageRing => _main.ShowUsageRing;

    public bool ShowNewSessionUsage => _main.ShowNewSessionUsage;

    public void OnShowNewSessionUsageChanged() => OnPropertyChanged(nameof(ShowNewSessionUsage));

    public void OnShowUsageRingChanged() => OnPropertyChanged(nameof(ShowUsageRing));

    // ------------------------------------------------------------------ files view

    /// <summary>The folder's files and the one picked among them.</summary>
    public FilesViewModel Files { get; } = new();

    /// <summary>The Files view instead of the chat (the switch in the middle of the title bar, Ctrl+Shift+E).</summary>
    [ObservableProperty]
    public partial bool IsFilesView { get; set; }

    /// <summary>The Chat / Files switch shows for a started session with a folder (not on the new-session screen), unless turned off.</summary>
    public bool CanShowFiles => _main.FilesViewEnabled && !IsNew && HasFolder;

    public void OnFilesViewEnabledChanged()
    {
        OnPropertyChanged(nameof(CanShowFiles));
        if (!CanShowFiles)
        {
            IsFilesView = false;
        }
    }

    [RelayCommand]
    private void ShowChat() => IsFilesView = false;

    [RelayCommand]
    private void ShowFiles() => IsFilesView = CanShowFiles;

    public void ToggleFilesView() => IsFilesView = !IsFilesView && CanShowFiles;

    /// <summary>Whether a name in the chat (<c>ActionState.Held</c>) is declared in the folder's code.</summary>
    public bool KnowsSymbol(string reference) => CanShowFiles && Files.CodeSearch.Find(reference).Count > 0;

    /// <summary>
    /// Whether clicking a file or file link in chat opens it inside Nomad instead of its default app.
    /// </summary>
    public bool OpenChatFilesInNomad => _main.Settings.OpenChatFilesInNomad;

    /// <summary>Opens a file linked from chat in the Files view at the given one-based line.</summary>
    public void OpenFile(string path, int? line = null)
    {
        if (!CanShowFiles || !File.Exists(path))
        {
            return;
        }

        IsFilesView = true;
        Files.OpenAt(path, line is int l ? (l - 1, 0) : null);
    }

    /// <summary>A name clicked in the chat: the Files view, at its declaration (Go To with the name when several match).</summary>
    public void OpenSymbol(string reference)
    {
        var found = CanShowFiles ? Files.CodeSearch.Find(reference) : [];
        if (found.Count == 0)
        {
            return;
        }

        IsFilesView = true;
        if (found.Count == 1)
        {
            Files.OpenAt(found[0].Path, (found[0].Line, found[0].Column), length: found[0].Name.Length);
        }
        else
        {
            Files.CodeSearch.Open(found[0].Name);
        }
    }

    public string ChatToolTip => _main.FilesViewGesture is { } key ? $"Chat ({key})" : "Chat";

    public string FilesToolTip => _main.FilesViewGesture is { } key ? $"Files ({key})" : "Files";

    public void OnFilesViewKeyChanged()
    {
        OnPropertyChanged(nameof(ChatToolTip));
        OnPropertyChanged(nameof(FilesToolTip));
    }

    /// <summary>The Files view has the tree on the right and the file on the left (a setting); off, the other way round.</summary>
    public bool FileTreeOnRight => _main.FileTreeOnRight;

    public void OnFileTreeSideChanged() => OnPropertyChanged(nameof(FileTreeOnRight));

    /// <summary>Only the current model's chip, the effort slider in the menu: a setting, and so for OpenCode until a model is starred.</summary>
    public bool CompactModelPicker => _main.CompactModelPicker || (IsOpenCode && Favorites.Count == 0);

    public void OnCompactModelPickerChanged()
    {
        OnPropertyChanged(nameof(CompactModelPicker));
        OnPropertyChanged(nameof(ShowMenuEffort));
    }

    [RelayCommand]
    private void ToggleActivity() => _main.ShowActivity = !_main.ShowActivity;

    /// <summary>
    /// Claude's and Antigravity's thinking written out in place (the setting), rather than folded.
    /// </summary>
    public bool ShowThinking => _main.ShowThinking;

    /// <summary>
    /// Thinking that stands on its own changes at once; thinking already folded into an activity group stays there, and
    /// shows written out once the chat is opened again.
    /// </summary>
    public void OnShowThinkingChanged()
    {
        OnPropertyChanged(nameof(ShowThinking));
        if (!IsClaudeCode && !IsAntigravity) return;

        foreach (var thinking in Items.OfType<ThinkingItem>())
        {
            thinking.IsNarration = NarratesInThinking;
        }

        ContentChanged?.Invoke();
    }

    [RelayCommand]
    private void ToggleThinking() => _main.ShowThinking = !_main.ShowThinking;

    #region Hook context

    /// <summary>
    /// Whether a task notification has been seen in the stored transcript.
    /// </summary>
    private bool _taskNotified;

    /// <summary>
    /// The latest prompt when the stored transcript last delivered a task notification.
    /// </summary>
    private UserMessageItem? _promptBeforeNotification;

    /// <summary>
    /// Show what hooks added to each prompt, folded under it.
    /// </summary>
    public bool ShowHookContext => _main.ShowHookContext;

    /// <summary>
    /// Refreshes the hook context visibility when the setting changes.
    /// </summary>
    public void OnShowHookContextChanged() => OnPropertyChanged(nameof(ShowHookContext));

    /// <summary>
    /// Toggles the visibility of hook context.
    /// </summary>
    [RelayCommand]
    private void ToggleHookContext() => _main.ShowHookContext = !_main.ShowHookContext;

    /// <summary>
    /// Adds hook output to its prompt, skipping output from task notifications in stored history.
    /// </summary>
    /// <param name="promptUuid">The prompt identified by the live CLI echo, when available.</param>
    private void AddHookContext(string text, string? promptUuid = null)
    {
        if (promptUuid is not null)
        {
            var added = _steered.GetValueOrDefault(promptUuid)
                ?? Items.OfType<UserMessageItem>().LastOrDefault(u => u.Uuid == promptUuid)
                ?? Items.OfType<UserMessageItem>().LastOrDefault();
            added?.AddHookContext(text);

            return;
        }

        // From a stored transcript: the latest prompt's, unless a task notification came after it.
        var prompt = Items.OfType<UserMessageItem>().LastOrDefault();
        if (_taskNotified && ReferenceEquals(prompt, _promptBeforeNotification)) return;

        prompt?.AddHookContext(text);
    }

    /// <summary>
    /// Records the prompt that preceded a task notification so the notification's hook text stays off that prompt.
    /// </summary>
    private void NoteTaskNotified()
    {
        _taskNotified = true;
        _promptBeforeNotification = Items.OfType<UserMessageItem>().LastOrDefault();
    }

    #endregion

    // ------------------------------------------------------------------ attachments

    /// <summary>Images and files pasted, dropped or picked into the composer, sent with the next prompt.</summary>
    public ObservableCollection<Attachment> Attachments { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    public void AddAttachments(IEnumerable<Attachment> attachments)
    {
        foreach (var attachment in attachments)
        {
            // The same file twice would only repeat its path.
            if (attachment.Path is null || !Attachments.Any(a => string.Equals(a.Path, attachment.Path, StringComparison.OrdinalIgnoreCase)))
            {
                Attachments.Add(attachment);
            }
        }

        OnAttachmentsChanged();
    }

    [RelayCommand]
    private void RemoveAttachment(Attachment image)
    {
        Attachments.Remove(image);
        OnAttachmentsChanged();
    }

    private void OnAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(ShowSendButton));
    }

    // ------------------------------------------------------------------ queue

    /// <summary>Prompts written while a turn ran: sent together when it ends, or at once with "Send now".</summary>
    public ObservableCollection<QueuedPrompt> Queued { get; } = [];

    public bool HasQueued => Queued.Count > 0;

    // "Send now" stopped the turn: the queue goes out when it has ended.
    private bool _sendQueuedOnStop;

    // The turn ended while a queued prompt was being edited: the queue goes out when the edit is done.
    private bool _sendAfterEdit;

    /// <summary>
    /// Identifies this chat to the chat tools (list_chats, send_to_chat) for as long as the window has it.
    /// </summary>
    public string ChatKey { get; private set; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// A message from another chat (send_to_chat), handled as one typed here: sent now when this chat is idle (starting its
    /// agent if it stopped), into a running turn at the agent's next step, and with OpenCode queued behind the turn.
    /// Returns where it went.
    /// </summary>
    public Task<MessageDelivery> ReceiveMessageAsync(string text) => DeliverAsync(text, null);

    /// <summary>
    /// A prompt from another device (a phone, through Nomad Hub), handled as one typed here: into the running turn when the
    /// agent can take it in at its next step, else queued behind the turn, and sent now when no turn runs. Returns where it went.
    /// </summary>
    public Task<MessageDelivery> ReceivePromptAsync(string text, string from, IReadOnlyList<Attachment>? attachments = null) =>
        DeliverAsync(text, from, attachments);

    private async Task<MessageDelivery> DeliverAsync(string text, string? from, IReadOnlyList<Attachment>? attachments = null)
    {
        attachments ??= [];
        // Two processes on one transcript would interleave it: the window or terminal running it keeps it, as for one typed here.
        if (!IsProcessRunning && SessionId is { } id && _main.IsRunningElsewhere(id))
        {
            return MessageDelivery.RunningElsewhere;
        }

        QueuedPrompt waiting;
        if (CanSteer && !text.TrimStart().StartsWith('/') && _backend is ISteerableBackend { CanSteer: true })
        {
            if (await SteerAsync(text, attachments, from) is not { } back)
            {
                return MessageDelivery.IntoTurn;
            }

            waiting = back; // It couldn't be written, so it waits in the queue instead.
        }
        else
        {
            waiting = Queue(text, attachments, from);
        }

        if (!IsTurnRunning && !await SendQueuedAsync())
        {
            return MessageDelivery.Failed;
        }

        return Queued.Contains(waiting) ? MessageDelivery.Queued : MessageDelivery.Sent;
    }

    public QueuedPrompt Queue(string text, IReadOnlyList<Attachment> attachments, string? from = null)
    {
        var prompt = new QueuedPrompt(text, attachments) { From = from };
        Queued.Add(prompt);
        OnPropertyChanged(nameof(HasQueued));
        return prompt;
    }

    [RelayCommand]
    private void RemoveQueued(QueuedPrompt prompt)
    {
        Queued.Remove(prompt);
        OnPropertyChanged(nameof(HasQueued));
        SendIfEditsDone();
    }

    /// <summary>Opens a queued prompt for editing (any other one being edited is saved first).</summary>
    public void EditQueued(QueuedPrompt prompt)
    {
        foreach (var other in Queued.Where(q => q.IsEditing && !ReferenceEquals(q, prompt)).ToList())
        {
            EndQueuedEdit(other, save: true);
        }

        prompt.EditText = prompt.Text;
        prompt.IsEditing = true;
    }

    /// <summary>Saves or drops an edit. Saved empty (and with nothing attached), the prompt leaves the queue.</summary>
    public void EndQueuedEdit(QueuedPrompt prompt, bool save)
    {
        if (!prompt.IsEditing)
        {
            return;
        }

        prompt.IsEditing = false;
        if (save)
        {
            var text = prompt.EditText.Trim();
            if (text.Length == 0 && prompt.Attachments.Count == 0)
            {
                Queued.Remove(prompt);
                OnPropertyChanged(nameof(HasQueued));
            }
            else
            {
                prompt.Text = text;
            }
        }

        SendIfEditsDone();
    }

    private void SendIfEditsDone()
    {
        if (_sendAfterEdit && !Queued.Any(q => q.IsEditing))
        {
            _sendAfterEdit = false;
            _ = SendQueuedAsync();
        }
    }

    /// <summary>Stops the running turn and sends the queue right away.</summary>
    [RelayCommand]
    private async Task SendQueuedNowAsync()
    {
        foreach (var editing in Queued.Where(q => q.IsEditing).ToList())
        {
            EndQueuedEdit(editing, save: true);
        }

        if (IsTurnRunning)
        {
            _sendQueuedOnStop = true;
            await StopAsync();
        }
        else
        {
            await SendQueuedAsync();
        }
    }

    /// <summary>Everything queued, as one prompt (as Claude Code merges queued messages). False when sending it failed.</summary>
    private async Task<bool> SendQueuedAsync()
    {
        _sendQueuedOnStop = false;
        if (Queued.Count == 0 || IsTurnRunning || IsPhoneSession)
        {
            return true;
        }

        // Not half-way through an edit: it goes out once that is saved or dropped.
        if (Queued.Any(q => q.IsEditing))
        {
            _sendAfterEdit = true;
            return true;
        }

        var text = string.Join("\n\n", Queued.Select(q => q.Text).Where(t => t.Length > 0));
        var attachments = Queued.SelectMany(q => q.Attachments).ToList();

        // Any of them from another device: the prompt names where each part came from ("Pixel 8, Desk PC").
        var from = Queued.Any(q => q.From is not null)
            ? string.Join(", ", Queued.Select(q => q.From ?? _main.Hub.ThisPcName).Distinct())
            : null;
        Queued.Clear();
        OnPropertyChanged(nameof(HasQueued));
        return await SendPromptAsync(text, attachments, from);
    }

    // ------------------------------------------------------------------ slash commands

    /// <summary>The "/" menu: Claude Code's commands matching what is typed after the slash.</summary>
    public ObservableCollection<CommandOption> CommandOptions { get; } = [];

    [ObservableProperty]
    public partial bool IsCommandMenuOpen { get; set; }

    // Esc closed the menu: it stays closed until the slash is typed again.
    private bool _commandMenuDismissed;

    private void UpdateCommandMenu()
    {
        var text = ComposerText;
        if (!text.StartsWith('/') || text.Any(char.IsWhiteSpace) || IsPhoneSession || !IsClaudeCode)
        {
            _commandMenuDismissed = false;
            IsCommandMenuOpen = false;
            return;
        }

        if (_commandMenuDismissed)
        {
            return;
        }

        var query = text[1..];
        var matches = _main.SlashCommands
            .Select(c => (Command: c, Rank: c.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0 : c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2))
            .Where(m => m.Rank < 2)
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.Command.Name.Contains(':'))
            .ThenBy(m => m.Command.Name, StringComparer.OrdinalIgnoreCase)
            .Select(m => m.Command)
            .ToList();

        CommandOptions.Clear();
        foreach (var command in matches)
        {
            CommandOptions.Add(new CommandOption(command));
        }

        if (CommandOptions.Count > 0)
        {
            CommandOptions[0].IsSelected = true;
        }

        IsCommandMenuOpen = CommandOptions.Count > 0;
    }

    public void MoveCommandSelection(int delta)
    {
        if (CommandOptions.Count == 0)
        {
            return;
        }

        var index = CommandOptions.ToList().FindIndex(o => o.IsSelected);
        var next = ((index < 0 ? 0 : index + delta) % CommandOptions.Count + CommandOptions.Count) % CommandOptions.Count;
        for (var i = 0; i < CommandOptions.Count; i++)
        {
            CommandOptions[i].IsSelected = i == next;
        }
    }

    public CommandOption? SelectedCommand => CommandOptions.FirstOrDefault(o => o.IsSelected);

    /// <summary>Puts <c>/name </c> in the composer; true when the command takes no arguments, so it can be sent as is.</summary>
    public bool AcceptCommand(CommandOption option)
    {
        IsCommandMenuOpen = false;
        _commandMenuDismissed = true;
        ComposerText = "/" + option.Name + " ";
        return !option.HasArgumentHint;
    }

    public void DismissCommandMenu()
    {
        _commandMenuDismissed = true;
        IsCommandMenuOpen = false;
    }

    // While the agent works: Enter sends the prompt into the turn (or queues it, with OpenCode), Ctrl+Enter stops it and
    // sends it at once.
    public string ComposerPlaceholder => HasSuggestion ? Suggestion! : IsNew ? "Describe a task or ask a question"
        : CanSteer ? $"Enter: {AgentName} reads it at its next step · Ctrl+Enter {(CtrlEnterQueues ? "queues it" : "stops it and sends")}"
        : IsTurnRunning ? (CtrlEnterQueues ? "Enter queues a message" : "Enter queues a message · Ctrl+Enter sends it now")
        : !IsClaudeCode ? "Ask a follow-up" : "Type / for commands";

    // ------------------------------------------------------------------ turn state

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendToolTip))]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    public partial bool IsTurnRunning { get; set; }

    public bool IsIdle => !IsTurnRunning;

    // The working row at the bottom of the transcript: what Claude is doing, and for how long.
    private DispatcherTimer? _workingTimer;
    private DateTime _turnStartUtc;

    /// <summary>"Thinking", the running tool group's summary ("Running a command"), or "Working".</summary>
    [ObservableProperty]
    public partial string WorkingText { get; set; } = "Working";

    /// <summary>"8s", "13m 11s".</summary>
    [ObservableProperty]
    public partial string WorkingElapsed { get; set; } = "";

    partial void OnIsTurnRunningChanged(bool value)
    {
        Files.IsAgentWorking = value;
        UpdateAwaiting();
        if (value)
        {
            _turnStartUtc = DateTime.UtcNow;
            Suggestion = _shelvedSuggestion = null; // It was a guess at this prompt.
            _workingTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => UpdateWorking());
            _workingTimer.Start();
            UpdateWorking();
        }
        else
        {
            _workingTimer?.Stop();
            _echoedGroup?.IsEchoed = false;
            _echoedGroup = null;
        }

        _main.OnTurnRunningChanged(this);
    }

    partial void OnSessionIdChanged(string? value) => _main.OnTurnRunningChanged(this);

    private void UpdateWorking()
    {
        var elapsed = DateTime.UtcNow - _turnStartUtc;
        WorkingElapsed = elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s" : $"{elapsed.Seconds}s";
        WorkingText = Items.LastOrDefault() switch
        {
            ThinkingItem { IsStreaming: true } or ToolGroupItem { IsThinking: true } => "Thinking",
            ToolGroupItem { IsRunning: true } group when group.Calls.LastOrDefault(c => c.IsRunning) is { } running => ToolText.RunningAction(running.Name, running.Input),
            AssistantTextItem { IsStreaming: true } => "Writing",
            PermissionItem { IsAnswered: false } => "Waiting for you",
            _ => "Working",
        };

        // The running group above saying the same thing fades out (its place kept).
        var echoed = IsTurnRunning && Items.LastOrDefault() is ToolGroupItem { IsRunning: true } last && SameStatus(last.Summary, WorkingText) ? last : null;
        if (!ReferenceEquals(echoed, _echoedGroup))
        {
            _echoedGroup?.IsEchoed = false;
            _echoedGroup = echoed;
        }

        echoed?.IsEchoed = true;

        // As the desktop app: waiting on you, thinking (also before anything has come back), the running tool's kind.
        WorkingActivity = PendingPermission is not null ? "blocked" : Items.LastOrDefault() switch
        {
            ThinkingItem { IsStreaming: true } or ToolGroupItem { IsThinking: true } or UserMessageItem => "think",
            ToolGroupItem { IsRunning: true } group when group.Calls.LastOrDefault(c => c.IsRunning) is { } call => ToolText.MarkActivity(call.Name, call.Input),
            _ => "default",
        };
    }

    private ToolGroupItem? _echoedGroup;

    private static bool SameStatus(string a, string b) =>
        string.Equals(a.TrimEnd('…', '.', ' '), b.TrimEnd('…', '.', ' '), StringComparison.OrdinalIgnoreCase);

    /// <summary>The working mark's animation: "think", "read", "search", "code", "write", "compose", "blocked", "default".</summary>
    [ObservableProperty]
    public partial string WorkingActivity { get; set; } = "think";

    /// <summary>The agent status line is shown once a turn ran in this app session.</summary>
    [ObservableProperty]
    public partial bool HasRun { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(IsStateRunning))]
    [NotifyPropertyChangedFor(nameof(IsStateDone))]
    [NotifyPropertyChangedFor(nameof(IsStateError))]
    [NotifyPropertyChangedFor(nameof(IsStateInterrupted))]
    [NotifyPropertyChangedFor(nameof(AgentMetaLine))]
    public partial AgentState State { get; set; }

    public string StateText => State switch
    {
        AgentState.Running => "Running",
        AgentState.Done => "Done",
        AgentState.Error => "Error",
        AgentState.Interrupted => "Interrupted",
        _ => "",
    };

    public bool IsStateRunning => State == AgentState.Running;

    public bool IsStateDone => State == AgentState.Done;

    public bool IsStateError => State == AgentState.Error;

    public bool IsStateInterrupted => State == AgentState.Interrupted;

    /// <summary>"Opus 5.5 · last turn 1:08 · 2.9k tokens · 13 tools".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentMetaLine))]
    public partial string AgentMeta { get; set; } = "";

    /// <summary>The muted part of the agent status line, after the state word.</summary>
    public string AgentMetaLine => State == AgentState.Running || AgentMeta.Length == 0
        ? "· " + ModelName
        : "· " + AgentMeta;

    /// <summary>Share of the context window used after the last turn (0..1), for the ring.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContextToolTip))]
    [NotifyPropertyChangedFor(nameof(ContextPercentText))]
    public partial double ContextFraction { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContextToolTip))]
    [NotifyPropertyChangedFor(nameof(ContextPercentText))]
    [NotifyPropertyChangedFor(nameof(ContextAmountText))]
    public partial long ContextTokens { get; set; }

    private void SetContext(long tokens)
    {
        if (tokens > 0)
        {
            ContextTokens = tokens;
            ContextFraction = Math.Clamp(tokens / (double)ContextWindowSize, 0, 1);
        }
    }

    public string ContextToolTip => ContextTokens > 0
        ? $"Context: {Format.Tokens(ContextTokens)} of {Format.Tokens(ContextWindowSize)} ({ContextFraction:P0})"
        : "Context: empty";

    [ObservableProperty]
    public partial bool IsLoadingHistory { get; set; }

    [ObservableProperty]
    public partial PermissionItem? PendingPermission { get; set; }

    partial void OnPendingPermissionChanged(PermissionItem? value) => _main.OnWaitingChanged(this);

    public bool IsProcessRunning => _backend?.IsProcessRunning == true;

    /// <summary>Renames the session inside its running Claude Code process; false when there is none or it refused.</summary>
    public async Task<bool> RenameProcessAsync(string title) =>
        _backend is ISessionRuntime { IsProcessRunning: true } runtime && await runtime.RenameAsync(title);

    /// <summary>
    /// The shared new-session usage layout.
    /// </summary>
    public UsageDashboardViewModel UsageDashboard => _main.UsageDashboard;

    /// <summary>
    /// Applies the usage card selection from the dashboard dialog.
    /// </summary>
    public void ApplyUsageDashboard() => _main.ApplyUsageDashboard();

    /// <summary>The ring's popup and the usage card: limits or costs for this session's backend.</summary>
    public UsageSource Usage => Backend switch
    {
        AgentBackends.OpenCode => _main.OpenCodeCost,
        AgentBackends.Codex => _main.CodexUsage,
        AgentBackends.Antigravity => _main.AntigravityUsage,
        _ => _main.Usage,
    };

    /// <summary>When the CLI process last started or sent anything; drives the idle timeout.</summary>
    public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>The turn is over but work it started runs on: the chat's waiting row, and the sidebar's waiting mark.</summary>
    [ObservableProperty]
    public partial bool IsAwaitingBackground { get; private set; }

    /// <summary>What it waits for: "Waiting for 6 background commands", "Waiting for an agent and a workflow".</summary>
    [ObservableProperty]
    public partial string AwaitingText { get; private set; } = "";

    private void UpdateAwaiting()
    {
        var commands = _backgroundTaskById.Values.Where(t => t.IsRunning).ToList();
        var agents = Subagents.Where(a => a.IsRunning).ToList();
        var workflows = Workflows.Where(w => w.IsRunning).ToList();
        var timers = _activeTimers.Values.ToList();
        var total = commands.Count + agents.Count + workflows.Count + timers.Count;
        if (total > 0)
        {
            AwaitingText = WaitingFor(commands, agents, workflows, timers);
        }

        IsAwaitingBackground = !IsTurnRunning && total > 0;
        _main.OnSubagentsChanged(this);
    }

    private static string WaitingFor(
        IReadOnlyList<BackgroundTaskViewModel> commands,
        IReadOnlyList<SubagentViewModel> agents,
        IReadOnlyList<WorkflowRunItem> workflows,
        IReadOnlyList<string> timers)
    {
        static string Count(int n, string what) => n == 1 ? (what[0] is 'a' ? "an " : "a ") + what : $"{n} {what}s";
        static string Clip(string text)
        {
            var line = ToolText.FirstLine(text);
            return line.Length <= 48 ? line : line[..47].TrimEnd() + "…";
        }

        var total = commands.Count + agents.Count + workflows.Count + timers.Count;
        if (total <= 2)
        {
            List<string> names =
            [
                .. commands.Select(c => Clip(c.Description)),
                .. agents.Select(a => Clip(a.Description)),
                .. workflows.Select(w => Clip(string.IsNullOrWhiteSpace(w.Name) ? "workflow" : w.Name)),
                .. timers.Select(Clip),
            ];
            return "Waiting for " + (names.Count == 1 ? names[0] : $"{names[0]} and {names[1]}");
        }

        List<string> parts = [];
        if (commands.Count > 0)
        {
            parts.Add(Count(commands.Count, "background command"));
        }

        if (agents.Count > 0)
        {
            parts.Add(Count(agents.Count, "agent"));
        }

        if (workflows.Count > 0)
        {
            parts.Add(Count(workflows.Count, "workflow"));
        }

        if (timers.Count > 0)
        {
            parts.Add(Count(timers.Count, "timer"));
        }

        var list = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return "Waiting for " + list;
    }

    /// <summary>A subagent, background command, workflow, or timer is still at work, so the idle timeout leaves the process alone.</summary>
    public bool HasBackgroundWork => _backgroundTaskById.Values.Any(t => t.IsRunning) || Subagents.Any(a => a.IsRunning) || HasRunningWorkflows || _activeTimers.Count > 0;

    /// <summary>Raised after items were added or grew, so the view can follow the bottom.</summary>
    public event Action? ContentChanged;

    // ------------------------------------------------------------------ commands

    [RelayCommand]
    public async Task SendAsync()
    {
        var text = ComposerText.Trim();
        if ((text.Length == 0 && Attachments.Count == 0) || IsPhoneSession)
        {
            return;
        }

        // "/model sonnet" switches like the model chips (asking first in a conversation), not behind their back.
        if (Attachments.Count == 0 && ModelFromCommand(text) is { } model)
        {
            ComposerText = "";
            await SelectModelAsync(model);
            return;
        }

        // Two processes on one transcript would interleave it: the window or terminal running it keeps it.
        if (!IsProcessRunning && SessionId is { } id && _main.IsRunningElsewhere(id))
        {
            Items.Add(new ErrorItem("This session is running in another Nomad window or a terminal. End it there first, or fork it here."));
            ContentChanged?.Invoke();
            return;
        }

        var images = Attachments.ToList();
        ComposerText = "";
        Attachments.Clear();
        OnAttachmentsChanged();

        // While the agent works, a prompt goes straight in and it reads it at its next step; with OpenCode, or for Ctrl+Enter,
        // it waits its turn (above the composer, with "Send now").
        if (IsTurnRunning)
        {
            // A slash command runs as a turn of its own once this one ends: it waits in the queue as before.
            if (CanSteer && !_queueOnly && !text.TrimStart().StartsWith('/') && _backend is ISteerableBackend { CanSteer: true })
            {
                if (await SteerAsync(text, images) is not null && !IsTurnRunning)
                {
                    await SendQueuedAsync();
                }
            }
            else
            {
                Queue(text, images);
            }

            return;
        }

        await SendPromptAsync(text, images);
    }

    /// <summary>The saved workflows Claude can run here (the + menu's "Run a workflow"), listed as the menu opens.</summary>
    public ObservableCollection<SavedWorkflow> SavedWorkflows { get; } = [];

    public bool HasSavedWorkflows => SavedWorkflows.Count > 0;

    public void RefreshSavedWorkflows()
    {
        var found = SavedWorkflow.List(Folder);
        if (!found.SequenceEqual(SavedWorkflows))
        {
            SavedWorkflows.Clear();
            foreach (var workflow in found)
            {
                SavedWorkflows.Add(workflow);
            }

            OnPropertyChanged(nameof(HasSavedWorkflows));
        }
    }

    /// <summary>Asks Claude to run a saved workflow (asking by name is the opt-in it needs); while it works, the ask waits its turn.</summary>
    [RelayCommand]
    private async Task RunSavedWorkflowAsync(SavedWorkflow workflow)
    {
        var text = $"Run the saved workflow \"{workflow.Name}\".";
        if (IsTurnRunning)
        {
            Queue(text, []);
            return;
        }

        await SendPromptAsync(text);
    }

    /// <summary>
    /// Sends a prompt into the turn the agent is running, as its terminal does with one typed mid-turn: it takes it in at its
    /// next step and carries on, so the turn and its state stay as they are.
    /// </summary>
    /// <param name="from">The device it came from (a phone, through Nomad Hub), shown on it here and to watching PCs; null for this PC.</param>
    /// <returns>
    /// Null once it went in. When it couldn't be written (the process ended just then) it waits in the queue instead, and that
    /// queued prompt is returned: the caller sends the queue if no turn runs.
    /// </returns>
    private async Task<QueuedPrompt?> SteerAsync(string text, IReadOnlyList<Attachment> attachments, string? from = null)
    {
        var images = attachments.Where(a => a.IsImage).ToList();
        var files = attachments.Where(a => a.IsFile).ToList();
        CloseGroup();
        var message = new UserMessageItem(text, null, DateTime.UtcNow, seen: false)
        {
            Images = images.Select(i => i.Preview!).ToList(),
            Files = files,
            FromDevice = from,
            IsSteered = true,
        };
        Items.Add(message);
        ContentChanged?.Invoke();
        _main.OnSessionActivity(this);
        var uuid = Guid.NewGuid().ToString();
        try
        {
            var sent = AttachedFiles.AddTo(text, files.Select(f => f.Path!));
            _steered[uuid] = message;
            _steeredInput[uuid] = (text, attachments, from);
            _waitingPrompts.Add(uuid);
            await ((ISteerableBackend)_backend!).SteerAsync(sent, images.Select(i => i.Image!).ToList(), uuid);
            try
            {
                _relay?.PublishPrompt(sent, uuid, from);
            }
            catch (Exception)
            {
                // Watching PCs miss it; the turn already has it, so it must not be queued a second time.
            }

            await BackgroundForWaitingPromptAsync();
            return null;
        }
        catch (Exception)
        {
            // Not lost: it waits in the queue, as it would have before, and goes out with the next prompt.
            _steered.Remove(uuid);
            _steeredInput.Remove(uuid);
            _waitingPrompts.Remove(uuid);
            Items.Remove(message);
            var queued = Queue(text, attachments, from);
            ContentChanged?.Invoke();
            return queued;
        }
    }

    /// <param name="from">The device the prompt came from, shown on it here and to watching PCs; null for this PC.</param>
    /// <returns>False when it couldn't be sent (the chat shows the error).</returns>
    public async Task<bool> SendPromptAsync(string text, IReadOnlyList<Attachment>? attachments = null, string? from = null)
    {
        attachments ??= [];
        var images = attachments.Where(a => a.IsImage).ToList();
        var files = attachments.Where(a => a.IsFile).ToList();
        var first = IsNew;
        var firstTitle = SessionTitles.Shorten(text.Length > 0 ? text : files.Count > 0 ? files[0].Name : "Image");
        if (first)
        {
            Title = InitialTitle ?? (text.Length > 0 ? UntitledTitle : firstTitle);
            _worktreePending = UseWorktree && !StartsInPlace && IsGitFolder && Folder is not null;
            IsNew = false;
        }

        CloseGroup();
        var uuid = Guid.NewGuid().ToString();

        // Codex's "/compact" compacts the thread and leaves no message in it, so there is nothing to rewind or fork to.
        var codexCompact = IsCodex && images.Count == 0 && files.Count == 0 && CodexBackend.IsCompactCommand(text);
        var message = new UserMessageItem(text, IsAntigravity || codexCompact ? null : uuid, DateTime.UtcNow, seen: false)
        {
            Images = images.Select(i => i.Preview!).ToList(),
            Files = files,
            FromDevice = from,

            // Codex keeps the id with the prompt, so it can rewind or fork to just before it.
            ParentUuid = IsCodex && !codexCompact ? uuid : null,
        };
        text = AttachedFiles.AddTo(text, files.Select(f => f.Path!));
        _unseen = message;
        ShowHeldSuggestions(); // Any still held belong to a turn before this prompt.
        Items.Add(message);
        IsTurnRunning = true;
        State = AgentState.Running;
        HasRun = true;
        ContentChanged?.Invoke();
        _main.OnSessionActivity(this);

        try
        {
            // Worktree on: the session works in a new worktree of the repository (tried again with the next prompt if git failed).
            if (_worktreePending && Folder is { } repo)
            {
                Folder = await GitInfo.AddWorktreeAsync(repo, WorktreeFrom);
                _worktreePending = false;
            }

            await EnsureBackendAsync();
            if (from is not null)
            {
                _relay?.ExpectPrompt(message.Uuid, from); // Watching PCs see it as sent from that device too.
            }

            await _backend!.SendPromptAsync(text, message.Uuid, images.Select(i => i.Image!).ToList());

            // The process now holds the rewind / fork point and the transcript will record it.
            _resumeAt = null;
            _forkFrom = null;
            if (first && Title == UntitledTitle)
            {
                _ = GenerateTitleAsync(_backend, text, firstTitle);
            }

            // A new session gets its bridge once the prompt gave it a name (the generated one, if it waits for that).
            _ = SyncRemoteControlAsync();
        }
        catch (Exception ex)
        {
            if (Title == UntitledTitle)
            {
                Title = firstTitle; // No CLI to name it.
            }

            if (from is not null)
            {
                _relay?.ForgetExpectedPrompt();
            }

            IsTurnRunning = false;
            State = AgentState.Error;
            Items.Add(new ErrorItem(ex.Message));
            ContentChanged?.Invoke();
            _main.OnSessionActivity(this);
            return false;
        }

        return true;
    }

    /// <summary>
    /// As the desktop app does: once, from the first prompt (trimmed, at most 2000 characters), the CLI generates a short
    /// title (stored with the session as its ai-title). "Untitled session" shows meanwhile; the shortened prompt if it
    /// fails. A rename in the meantime wins, and with CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC set nothing is asked.
    /// </summary>
    private async Task GenerateTitleAsync(IAgentBackend backend, string prompt, string fallback)
    {
        string? title = null;
        try
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC")))
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                title = SessionTitles.Clean(await backend.GenerateTitleAsync(SessionTitles.Description(prompt), persist: true, timeout.Token));
            }
        }
        catch (Exception)
        {
            // The shortened prompt stands in.
        }

        if (Title == UntitledTitle && RenamedTitle is null)
        {
            Title = title ?? fallback;
            _main.OnSessionTitleChanged(this);
        }

        // The bridge waited for the name, as claude.ai keeps the first one it gets.
        await SyncRemoteControlAsync();
    }

    /// <summary>A new session's title until its generated one arrives.</summary>
    public const string UntitledTitle = "Untitled session";

    [RelayCommand]
    public async Task StopAsync()
    {
        _stopRequested = true;
        StopAgentTools();
        _pendingFolderMove = null;
        RefreshSteerHints();
        if (_movingFolder)
        {
            _cancelFolderMove = true;
        }

        if (_backend is not null && IsTurnRunning)
        {
            await _backend.InterruptAsync();
        }
    }

    [RelayCommand]
    public async Task SelectModelAsync(string id)
    {
        if (Model == id)
        {
            PendingModel = null;
            return;
        }

        // A conversation with history is cached for its model: switching rereads all of it, so ask first.
        if (_main.Settings.ConfirmModelSwitch && Items.OfType<UserMessageItem>().Any())
        {
            PendingModel = id;
            return;
        }

        await SwitchModelAsync(id);
    }

    /// <summary>A model switch waiting for the card above the composer to confirm it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingModel), nameof(PendingModelTitle), nameof(PendingModelText))]
    public partial string? PendingModel { get; set; }

    public bool HasPendingModel => PendingModel is not null;

    public string PendingModelTitle => $"Switch this conversation to {Catalog.ModelName(PendingModel)}?";

    public string PendingModelText =>
        $"The conversation is cached for {Catalog.ModelName(Model)}. {Catalog.ModelName(PendingModel)}'s first reply reads all of it again, " +
        "which is slower and uses more of your plan.";

    [RelayCommand]
    private async Task ConfirmModelSwitchAsync(string? how)
    {
        if (PendingModel is not { } id)
        {
            return;
        }

        PendingModel = null;
        if (how == "always")
        {
            _main.Settings.ConfirmModelSwitch = false;
            _main.SaveSettings();
        }

        await SwitchModelAsync(id);
    }

    [RelayCommand]
    private void CancelModelSwitch() => PendingModel = null;

    /// <summary>The model "/model &lt;id or name&gt;" names ("sonnet", "Opus 5.5", "claude-haiku-5-5"), or null.</summary>
    private string? ModelFromCommand(string text)
    {
        if (!text.StartsWith("/model ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // The four first, so a family name ("fable") is the menu's own model of it; then the CLI's others by id or name.
        var arg = text[7..].Trim();
        var model = Catalog.Models.FirstOrDefault(m =>
            string.Equals(m.Id, arg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.DisplayName, arg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.DisplayName.Split(' ')[0], arg, StringComparison.OrdinalIgnoreCase))?.Id;

        return model ?? _main.Settings.ClaudeModels.FirstOrDefault(m =>
            string.Equals(m.Id, arg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Name, arg, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private async Task SwitchModelAsync(string id)
    {
        if (IsAntigravity && _backend is { IsProcessRunning: true } antigravity)
        {
            try
            {
                _restartRequired |= !await antigravity.SetModelAsync(id);
                Model = id;
                var effort = _main.EffortFor(id);
                if (!_restartRequired) _restartRequired = !await antigravity.SetEffortAsync(effort);

                Effort = effort;
            }
            catch (InvalidOperationException ex)
            {
                Items.Add(new ErrorItem(ex.Message));
                ContentChanged?.Invoke();
            }

            return;
        }

        Model = id;
        if (_backend is { IsProcessRunning: true } backend && !await backend.SetModelAsync(id))
        {
            _restartRequired = true;
        }

        if (IsOpenCode)
        {
            // The next OpenCode session starts on it too.
            ModelFilter = "";
            _main.Settings.OpenCodeModel = id;
            _main.SaveSettings();
        }
        else if (IsCodex)
        {
            _main.Settings.CodexModel = id;
            _main.SaveSettings();
        }
        else if (IsAntigravity)
        {
            _main.Settings.AntigravityModel = id;
            _main.SaveSettings();
        }

        // Each model comes back at the effort last chosen with it.
        await ApplyEffortAsync(_main.EffortFor(id));
    }

    /// <summary>
    /// The mode a new session on this backend starts in: the settings' default, where the backend offers it.
    /// </summary>
    private string DefaultMode() => SupportsMode(_main.Settings.DefaultPermissionMode) ? _main.Settings.DefaultPermissionMode : "default";

    /// <summary>
    /// Whether this session's backend offers <paramref name="mode"/>.
    /// </summary>
    private bool SupportsMode(string mode) => IsAntigravity
        ? Catalog.AntigravityModeDescription(mode) is not null
        : !(IsOpenCode && mode == "auto");

    /// <summary>A mode was picked on this session (so the default no longer applies to it).</summary>
    private bool _modePicked;

    /// <summary>
    /// The new-session page is kept between visits: until a mode is picked on it, it follows the default mode, also
    /// when that changes in the settings meanwhile.
    /// </summary>
    public void ApplyDefaultMode()
    {
        if (IsNew && !_modePicked)
        {
            PermissionMode = DefaultMode();
        }
    }

    [RelayCommand]
    public async Task SelectModeAsync(string id)
    {
        if (IsAntigravity && Catalog.AntigravityModeDescription(id) is null) return;

        if (PermissionMode == id)
        {
            return;
        }

        var previous = PermissionMode;
        PermissionMode = id;
        _modePicked = true;
        if (_backend is { IsProcessRunning: true } backend)
        {
            _suppressModeSync = true;
            try
            {
                if (!await backend.SetPermissionModeAsync(id))
                {
                    // e.g. bypassPermissions needs a process launched with it: restart before the next prompt.
                    _restartRequired = true;
                }
            }
            catch (InvalidOperationException ex) when (IsAntigravity)
            {
                PermissionMode = previous;
                Items.Add(new ErrorItem(ex.Message));
                ContentChanged?.Invoke();
            }
            finally
            {
                _suppressModeSync = false;
            }
        }
    }

    [RelayCommand]
    public async Task SelectEffortAsync(string id)
    {
        _main.RememberEffort(Model, id);
        await ApplyEffortAsync(id);
    }

    private async Task ApplyEffortAsync(string id)
    {
        if (Effort == id)
        {
            return;
        }

        // Claude Code has no flag that clears the effort: back to Default needs a restart. OpenCode takes a variant
        // (or none) with each prompt.
        if (IsAntigravity && _backend is { IsProcessRunning: true } antigravity && !_restartRequired)
        {
            try
            {
                _restartRequired = !await antigravity.SetEffortAsync(id);
            }
            catch (InvalidOperationException ex)
            {
                Items.Add(new ErrorItem(ex.Message));
                ContentChanged?.Invoke();
                return;
            }

            Effort = id;
            return;
        }

        Effort = id;
        if (!(IsAntigravity && _restartRequired) && _backend is { IsProcessRunning: true } backend
            && ((string.IsNullOrEmpty(id) && IsClaudeCode) || !await backend.SetEffortAsync(id)))
        {
            _restartRequired = true;
        }
    }

    [RelayCommand]
    public async Task ToggleFastModeAsync()
    {
        FastMode = !FastMode;
        if (_backend is { IsProcessRunning: true } backend && !await backend.SetFastModeAsync(FastMode))
        {
            _restartRequired = true;
        }
    }

    [RelayCommand]
    public async Task ToggleUltracodeAsync()
    {
        Ultracode = !Ultracode;
        if (_backend is { IsProcessRunning: true } backend && !await backend.SetWorkflowSettingsAsync(Ultracode, null))
        {
            _restartRequired = true;
        }
    }

    /// <summary>The workflow size setting changed: the running process takes it.</summary>
    public async Task ApplyWorkflowSizeAsync()
    {
        if (_backend is { IsProcessRunning: true } backend)
        {
            await backend.SetWorkflowSettingsAsync(null, WorkflowSize);
        }
    }

    /// <summary>
    /// Remote Control on or off. Turning it on for a stored session without a process starts one
    /// (resuming the session), since only a running process can be reached from the phone.
    /// </summary>
    [RelayCommand]
    public async Task ToggleRemoteControlAsync()
    {
        IsRemoteControl = !IsRemoteControl;
        _remoteFailedBackend = null;
        if (IsRemoteControl && !IsNew && SessionId is not null && _backend is not { IsProcessRunning: true })
        {
            await WakeAsync();
            return;
        }

        await SyncRemoteControlAsync();
    }

    private IAgentBackend? _remoteOnBackend;
    private IAgentBackend? _remoteFailedBackend;
    private string? _bridgeSessionId;
    private bool _remoteSyncing;

    /// <summary>Brings the running process's bridge in line with <see cref="IsRemoteControl"/>.</summary>
    private async Task SyncRemoteControlAsync()
    {
        if (!IsClaudeCode || _remoteSyncing || _backend is not { IsProcessRunning: true } backend || backend is RelayBackend || ReferenceEquals(backend, _remoteFailedBackend))
        {
            return;
        }

        var on = IsRemoteControl;
        if (on == ReferenceEquals(_remoteOnBackend, backend) || (on && Title == UntitledTitle))
        {
            return;
        }

        var generation = backend is ISessionRuntime runtime ? runtime.ProcessGeneration : 0;
        _remoteSyncing = true;
        try
        {
            if (on)
            {
                var name = string.IsNullOrWhiteSpace(Title) ? "Nomad session" : Title;
                var reattach = SessionId is { } id && _main.Settings.RemoteControlBridges.TryGetValue(id, out var bridge) ? bridge : null;
                var info = await backend.SetRemoteControlAsync(true, name, reattach);
                if (info?.SessionUrl is null && reattach is not null && IsSameBackendGeneration(backend, generation))
                {
                    // The old claude.ai session is gone: start a fresh one.
                    info = await backend.SetRemoteControlAsync(true, name);
                }

                if (!IsSameBackendGeneration(backend, generation))
                {
                    return;
                }

                if (info?.SessionUrl is { } url)
                {
                    _remoteOnBackend = backend;
                    RemoteControlUrl = url;
                    _bridgeSessionId = info.BridgeSessionId;
                    RememberBridge();
                }
                else
                {
                    _remoteFailedBackend = backend;
                    RemoteControlState = "failed";
                }
            }
            else
            {
                await backend.SetRemoteControlAsync(false, null);
                _remoteOnBackend = null;
                RemoteControlUrl = null;
                RemoteControlState = "";
                if (SessionId is { } id && _main.Settings.RemoteControlBridges.Remove(id))
                {
                    _main.SaveSettings();
                }
            }
        }
        finally
        {
            _remoteSyncing = false;
        }

        // The switch may have flipped again while the request ran.
        if (IsRemoteControl != ReferenceEquals(_remoteOnBackend, _backend))
        {
            await SyncRemoteControlAsync();
        }
    }

    private bool IsSameBackendGeneration(IAgentBackend backend, long generation) =>
        ReferenceEquals(backend, _backend) && (backend is not ISessionRuntime runtime || runtime.ProcessGeneration == generation);

    private void RememberBridge()
    {
        if (SessionId is { } id && _bridgeSessionId is { } bridge && IsRemoteControl)
        {
            _main.Settings.RememberBridge(id, bridge);
            _main.SaveSettings();
        }
    }

    private void ForgetBridgeProcess()
    {
        _remoteOnBackend = null;
        _remoteFailedBackend = null;
        RemoteControlUrl = null;
        RemoteControlState = "";
    }

    /// <summary>The first prompt went out with Worktree on and the worktree is still to be made.</summary>
    private bool _worktreePending;

    public void SetFolder(string? folder)
    {
        if (!IsNew)
        {
            return; // A running conversation keeps its folder.
        }

        // Remembered as a recent folder once a prompt is sent (MainViewModel.OnSessionActivity).
        Folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
    }

    /// <summary>
    /// Enter / Esc on a pending permission or question card. <paramref name="pickDefaults"/> (dev hook)
    /// answers a question with its first options instead of waiting for a choice.
    /// </summary>
    public void AnswerPending(PermissionChoice choice, bool pickDefaults = false) => _ = AnswerPendingAsync(choice, pickDefaults);

    /// <summary>As <see cref="AnswerPending"/>, and says how it went: null once the agent has the answer.</summary>
    public Task<string?> AnswerPendingAsync(PermissionChoice choice, bool pickDefaults = false)
    {
        if (PendingPermission is not { IsAnswered: false } pending)
        {
            return Task.FromResult<string?>("That request is no longer the one waiting.");
        }

        if (pickDefaults && pending is QuestionItem question && choice != PermissionChoice.Deny)
        {
            question.PickDefaults();
        }

        return AnswerAsync(pending, choice);
    }

    /// <summary>Expands every tool group (dev hook for screenshots).</summary>
    public void ExpandAllTools()
    {
        foreach (var group in Items.OfType<ToolGroupItem>())
        {
            group.IsExpanded = true;
        }

        foreach (var thinking in Items.OfType<ThinkingItem>().Concat(Items.OfType<ToolGroupItem>().SelectMany(g => g.Entries.OfType<ThinkingItem>())))
        {
            thinking.IsExpanded = true;
        }
    }

    // ------------------------------------------------------------------ history

    /// <summary>Fills the transcript from a stored session (no process is started until the next prompt).</summary>
    public void LoadHistory(SessionSummary summary, SessionHistory history)
    {
        SessionId = history.SessionId;
        LoadAdditionalFolders(history.SessionId);
        Title = summary.Title;
        IsNew = false;
        // The summary's folder is where the chat was started. The history's is only the first one in what was read,
        // which for a long transcript is its end: wherever the shell had moved by then.
        Folder = _main.Settings.MovedSessionFolders.GetValueOrDefault(SessionId) ?? summary.WorkingDirectory ?? history.WorkingDirectory;
        if (!string.IsNullOrEmpty(history.Model))
        {
            Model = history.Model;
        }

        Items.Clear();
        _calls.Clear();
        _groupOfCall.Clear();
        _blocks.Clear();
        _openGroup = null;
        _unseen = null;
        _heldSuggestions.Clear();
        _historyCount = 0;
        AppendHistory(history, summary.LastActivityUtc);
    }

    private static Avalonia.Media.Imaging.Bitmap? DecodeImage(HistoryImage image)
    {
        try
        {
            using var stream = new MemoryStream(Convert.FromBase64String(image.Base64));
            return new Avalonia.Media.Imaging.Bitmap(stream);
        }
        catch (Exception)
        {
            return null; // Corrupt or a type Skia can't read.
        }
    }

    /// <summary>Adds the history items not shown yet (all of them on the first load).</summary>
    private void AppendHistory(SessionHistory history, DateTime fallbackTimeUtc)
    {
        if (history.Items.Count <= _historyCount)
        {
            if (!IsPhoneSession) ShowHeldSuggestions(); // The phone's turn is over: nothing came after its cards.

            return;
        }

        _deferGroupRefresh = true;
        var dirtyGroups = new HashSet<ToolGroupItem>();
        try
        {
            foreach (var item in history.Items.Skip(_historyCount))
            {
                switch (item)
                {
                    case HistoryUserMessage u:
                        // A prompt sent into the running turn is no turn's end: the turn's cards wait for it.
                        if (!u.IsQueued) ShowHeldSuggestions();

                        CloseGroup();
                        var (promptText, promptFiles) = AttachedFiles.Split(u.Text);
                        Items.Add(new UserMessageItem(promptText, u.Uuid, u.TimestampUtc ?? fallbackTimeUtc, seen: true)
                        {
                            ParentUuid = u.ParentUuid,
                            Files = promptFiles,
                            Images = u.Images.Select(DecodeImage).OfType<Avalonia.Media.Imaging.Bitmap>().ToList(),
                            IsSteered = u.IsQueued,
                        });
                        break;
                    case HistoryAssistantText a:
                        CloseGroup();
                        Items.Add(new AssistantTextItem(a.MessageId, -1, a.Text, streaming: false) { WrittenUtc = a.TimestampUtc });
                        break;
                    case HistoryHookContext h:
                        AddHookContext(h.Text);
                        break;
                    case HistoryThinking t:
                        AddThinking(new ThinkingItem("", -1, t.Text, streaming: false, NarratesInThinking));
                        break;
                    case HistoryToolCall c:
                        var call = AddCall(c.ToolUseId, c.Name);
                        call.SetInput(c.Input);
                        if (_groupOfCall.TryGetValue(c.ToolUseId, out var addedGroup)) dirtyGroups.Add(addedGroup);
                        break;
                    case HistoryToolResult r:
                        CompleteCall(r.ToolUseId, r.IsError, r.Text, r.Structured, r.Images);
                        if (_groupOfCall.TryGetValue(r.ToolUseId, out var doneGroup)) dirtyGroups.Add(doneGroup);
                        break;
                    case HistoryNotice n:
                        if (n.IsTaskNotification) NoteTaskNotified();

                        // Its card says it ended.
                        if (Workflows.Count > 0 && n.Text.StartsWith("Dynamic workflow \"", StringComparison.Ordinal)) break;

                        CloseGroup();
                        Items.Add(new NoticeItem(n.Text));
                        break;
                }
            }
        }
        finally
        {
            _deferGroupRefresh = false;
            foreach (var group in dirtyGroups)
            {
                group.Refresh();
            }
        }

        _historyCount = history.Items.Count;

        // While the phone runs it, the last tool calls may still be working.
        if (!IsPhoneSession)
        {
            FinishOpenCalls();
        }

        // Its workflow runs, finished from their files.
        _ = LoadWorkflowRunsAsync(Workflows, live: IsPhoneSession);

        CloseGroup();
        MarkResponseEnds();

        // The phone may still be running the last turn: its cards wait for the next prompt.
        if (!IsPhoneSession) ShowHeldSuggestions();

        ContentChanged?.Invoke();
    }

    // ------------------------------------------------------------------ phone sessions

    private int _historyCount;
    private string? _phoneFile;
    private long _phoneFileLength;
    private DispatcherTimer? _phoneTimer;
    private bool _phoneReading;

    /// <summary>
    /// Started from the phone and running there: Nomad shows the transcript as it grows, and the
    /// composer waits until the phone's process ends (then the next prompt resumes it here).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowComposer))]
    public partial bool IsPhoneSession { get; set; }

    public bool ShowComposer => !IsPhoneSession;

    /// <summary>
    /// Ends the phone's process and continues here. Remote Control reattaches to the same claude.ai
    /// session, so the app keeps showing it and can still send prompts (now to Nomad's process).
    /// </summary>
    [RelayCommand]
    private async Task TakeOverAsync()
    {
        if (!IsPhoneSession || _phone is not { } phone)
        {
            return;
        }

        if (SessionId is { } id)
        {
            _main.Settings.RememberBridge(id, phone.RemoteId);
            _main.SaveSettings();
        }

        IsRemoteControl = true;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(phone.ProcessId);
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            // Already gone.
        }

        _main.OnPhoneSessionEnded(this);
        SetPhoneSession(null, null);
        await WakeAsync();
    }

    private Nomad.Core.Remote.PhoneSessionProcess? _phone;

    public void SetPhoneSession(Nomad.Core.Remote.PhoneSessionProcess? phone, string? file)
    {
        _phone = phone;
        var running = phone is not null;
        if (running && file is not null)
        {
            _phoneFile = file;
            IsPhoneSession = true;
            _phoneTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => _ = ReadPhoneTranscriptAsync());
            _phoneTimer.Start();
        }
        else if (IsPhoneSession)
        {
            IsPhoneSession = false;
            _phoneTimer?.Stop();
            _ = ReadPhoneTranscriptAsync(final: true);
        }
    }

    private async Task ReadPhoneTranscriptAsync(bool final = false)
    {
        if (_phoneReading || _phoneFile is not { } file)
        {
            return;
        }

        long length;
        try
        {
            length = new FileInfo(file).Length;
        }
        catch (IOException)
        {
            return;
        }

        if (length == _phoneFileLength && !final)
        {
            return;
        }

        _phoneReading = true;
        try
        {
            var history = await Task.Run(() => SessionStore.LoadHistory(file));
            _phoneFileLength = length;
            if (IsNew && history.Items.OfType<HistoryUserMessage>().FirstOrDefault() is { } first)
            {
                IsNew = false;
                if (string.IsNullOrEmpty(Title))
                {
                    Title = SessionTitles.Shorten(first.Text.Length > 0 ? first.Text : "Image");
                }
            }

            AppendHistory(history, DateTime.UtcNow);
            if (final)
            {
                FinishOpenCalls();
            }

            LastActivityUtc = DateTime.UtcNow;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Being written: the next tick tries again.
        }
        finally
        {
            _phoneReading = false;
        }
    }

    // ------------------------------------------------------------------ backend

    /// <summary>
    /// The backend start in progress, which a second caller waits for rather than tearing it down mid-start.
    /// </summary>
    private Task? _backendStart;

    /// <summary>
    /// Starts the backend unless it runs; a wake and a prompt arriving together share one start.
    /// </summary>
    private async Task EnsureBackendAsync()
    {
        while (_backendStart is { IsCompleted: false } running)
        {
            try
            {
                await running;
            }
            catch
            {
                // Its own caller reports the failure; this one tries again below.
            }
        }

        var start = StartBackendIfNeededAsync();
        _backendStart = start;
        await start;
    }

    /// <summary>
    /// Replaces a stopped (or restart-pending) backend with a started one.
    /// </summary>
    private async Task StartBackendIfNeededAsync()
    {
        await AwaitWatchStartingAsync();

        if (_backend is RelayBackend { IsProcessRunning: true } && !_restartRequired)
        {
            return;
        }

        if (_backend is ISessionRuntime runningRuntime
            && runningRuntime.IsProcessRunning
            && !_restartRequired
            && string.Equals(runningRuntime.Backend, Backend, StringComparison.Ordinal))
        {
            var restarted = await StartRuntimeAsync(runningRuntime, forceRestart: false);
            if (restarted)
            {
                OnLocalProcessStarted(runningRuntime);
            }

            return;
        }

        if (_backend is RelayBackend oldRelay)
        {
            _backend = null;
            DetachRelay();
            await oldRelay.DisposeAsync();
        }

        if (await EnsureHubHostAsync() is { } relay)
        {
            _restartRequired = false;
            if (_backend is ISessionRuntime oldRuntime)
            {
                DetachRuntime(oldRuntime);
                _backend = null;
                DetachRelay();
                await _main.SessionHost.RemoveAsync(ChatKey);
            }

            await StartRelayAsync(relay);
            return;
        }

        var forceRestart = _restartRequired;
        _restartRequired = false;

        Folder ??= _main.CreateScratchFolder();
        var runtime = _main.SessionHost.GetOrCreate(ChatKey, Backend);
        if (!ReferenceEquals(_backend, runtime))
        {
            if (_backend is ISessionRuntime previous)
            {
                DetachRuntime(previous);
                DetachRelay();
                await previous.StopAsync();
            }

            AttachRuntime(runtime);
        }

        AttachRelay(runtime);
        if (await StartRuntimeAsync(runtime, forceRestart))
        {
            OnLocalProcessStarted(runtime);
        }
    }

    private void AttachRuntime(ISessionRuntime runtime)
    {
        _backend = runtime;
        _runtimeEventHandler = env => EnqueueEvent(runtime, env.Event, env.ProcessGeneration);
        runtime.EnvelopedEventReceived += _runtimeEventHandler;
    }

    private void DetachRuntime(ISessionRuntime runtime)
    {
        if (_runtimeEventHandler is { } handler)
        {
            runtime.EnvelopedEventReceived -= handler;
            _runtimeEventHandler = null;
        }
    }

    private async Task<bool> StartRuntimeAsync(ISessionRuntime runtime, bool forceRestart)
    {
        if (forceRestart)
        {
            runtime.RequestRestart();
        }

        try
        {
            return await runtime.EnsureStartedAsync(StartOptions(), HasBackgroundWork, IsForkSourceRunning);
        }
        catch
        {
            if (ReferenceEquals(_backend, runtime) && !runtime.IsProcessRunning)
            {
                DetachRuntime(runtime);
                _backend = null;
                DetachRelay();
                _main.OnAliveChanged(this);
            }

            throw;
        }
    }

    private void OnLocalProcessStarted(ISessionRuntime runtime)
    {
        if (_relay is null)
        {
            AttachRelay(runtime);
        }

        ForgetBridgeProcess();
        LastActivityUtc = DateTime.UtcNow;
        _main.OnAliveChanged(this);

        // A stored session can be reached at once; a new one waits for its first prompt (and name).
        if (SessionId is not null)
        {
            _ = SyncRemoteControlAsync();
        }
    }

    private bool IsForkSourceRunning(string fromSessionId) =>
        _main.IsRunningElsewhere(fromSessionId) || _main.OpenChats.Any(s => s.SessionId == fromSessionId && s.IsProcessRunning);

    private readonly System.Collections.Concurrent.ConcurrentQueue<(IAgentBackend Source, long Generation, AgentEvent Event)> _pendingEvents = new();
    private int _drainScheduled;
    private bool _deferGroupRefresh;
    private static readonly TimeSpan EventDrainBudget = TimeSpan.FromMilliseconds(12);

    /// <summary>
    /// Queues a backend event for the UI thread and schedules a single Background-priority drain pass so bursts of
    /// streaming tokens are coalesced and never starve user input or window messages.
    /// </summary>
    private void EnqueueEvent(IAgentBackend source, AgentEvent e, long generation = 0)
    {
        _pendingEvents.Enqueue((source, generation, e));
        if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(DrainEvents, DispatcherPriority.Background);
        }
    }

    private void DrainEvents()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_pendingEvents.TryDequeue(out var next))
        {
            if (next.Event is TextDeltaEvent td)
            {
                Apply(next.Source, next.Generation, MergeTextDeltas(next.Source, next.Generation, td));
            }
            else if (next.Event is ThinkingDeltaEvent thd)
            {
                Apply(next.Source, next.Generation, MergeThinkingDeltas(next.Source, next.Generation, thd));
            }
            else
            {
                Apply(next.Source, next.Generation, next.Event);
            }

            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) >= EventDrainBudget)
            {
                break;
            }
        }

        Volatile.Write(ref _drainScheduled, 0);
        if (!_pendingEvents.IsEmpty && Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(DrainEvents, DispatcherPriority.Background);
        }
    }

    private TextDeltaEvent MergeTextDeltas(IAgentBackend source, long generation, TextDeltaEvent first)
    {
        System.Text.StringBuilder? sb = null;
        while (_pendingEvents.TryPeek(out var peek)
            && ReferenceEquals(peek.Source, source)
            && peek.Generation == generation
            && peek.Event is TextDeltaEvent more
            && more.Index == first.Index
            && more.MessageId == first.MessageId
            && more.ParentToolUseId == first.ParentToolUseId)
        {
            _pendingEvents.TryDequeue(out _);
            sb ??= new System.Text.StringBuilder(first.Text);
            sb.Append(more.Text);
        }

        return sb is null ? first : first with { Text = sb.ToString() };
    }

    private ThinkingDeltaEvent MergeThinkingDeltas(IAgentBackend source, long generation, ThinkingDeltaEvent first)
    {
        System.Text.StringBuilder? sb = null;
        while (_pendingEvents.TryPeek(out var peek)
            && ReferenceEquals(peek.Source, source)
            && peek.Generation == generation
            && peek.Event is ThinkingDeltaEvent more
            && more.Index == first.Index
            && more.MessageId == first.MessageId
            && more.ParentToolUseId == first.ParentToolUseId)
        {
            _pendingEvents.TryDequeue(out _);
            sb ??= new System.Text.StringBuilder(first.Text);
            sb.Append(more.Text);
        }

        return sb is null ? first : first with { Text = sb.ToString() };
    }

    /// <summary>
    /// What the backend starts with: the session's folders, model, mode and the session to resume or fork.
    /// </summary>
    private AgentStartOptions StartOptions() => new()
    {
        WorkingDirectory = Folder,
        AdditionalDirectories = AdditionalFolders.Select(f => f.Id).ToArray(),
        Model = Model,
        PermissionMode = PermissionMode,
        Effort = string.IsNullOrEmpty(Effort) ? null : Effort,
        ThinkingDisplay = "summarized",
        PromptSuggestions = _main.Settings.PromptSuggestions,
        SuggestNewChats = _main.Settings.SuggestsNewChatsIn(Folder),
        FastMode = FastMode,
        Ultracode = Ultracode,
        WorkflowSize = _main.Settings.WorkflowSize,
        ResumeSessionId = SessionId ?? _forkFrom,
        ResumeSessionAt = _resumeAt,
        ForkSession = SessionId is null && _forkFrom is not null,
        SystemPromptFile = _main.Settings.SystemPromptFor(Folder, codex: IsCodex),
        ChatKey = ChatKey,
        CliPath = _main.Settings.CliPath,
        ExtraArguments = _main.Dev.ExtraCliArguments,
    };

    public bool IsAttachedToRuntime(string key) =>
        _backend is ISessionRuntime rt && string.Equals(rt.Key, key, StringComparison.Ordinal);

    /// <summary>
    /// Reattaches this view model to a session already running inside an external daemon, replaying
    /// any buffered in-flight turn events so streaming output and pending permissions resume seamlessly.
    /// </summary>
    public void AttachToRunningRuntime(ISessionRuntime runtime, SessionSnapshot snapshot)
    {
        if (_backend is ISessionRuntime previous && !ReferenceEquals(previous, runtime))
        {
            DetachRuntime(previous);
        }

        ChatKey = runtime.Key;
        if (!string.IsNullOrEmpty(snapshot.SessionId) && SessionId is null)
        {
            SessionId = snapshot.SessionId;
            IsNew = false;
        }

        if (!string.IsNullOrEmpty(snapshot.WorkingDirectory) && Folder is null)
        {
            Folder = snapshot.WorkingDirectory;
            Files.SetFolder(Folder);
        }

        if (!string.IsNullOrEmpty(snapshot.Model))
        {
            Model = snapshot.Model;
        }

        if (!string.IsNullOrEmpty(snapshot.PermissionMode))
        {
            PermissionMode = snapshot.PermissionMode;
        }

        AttachRuntime(runtime);
        AttachRelay(runtime);
        LastActivityUtc = snapshot.LastActivityUtc;
        HasRun = true;
        IsTurnRunning = snapshot.IsTurnRunning;
        State = snapshot.IsTurnRunning ? AgentState.Running : AgentState.Idle;
        if (snapshot.ContextTokens > 0)
        {
            SetContext(snapshot.ContextTokens);
        }

        if (snapshot.IsTurnRunning && snapshot.BufferedEvents.Count > 0)
        {
            // When the buffer holds the whole in-flight turn, replace any partially flushed items from this turn
            // after the turn's UserMessageItem so replaying the live buffer never duplicates paragraphs or tool groups.
            if (!snapshot.BufferTruncated)
            {
                TrimPartialInFlightTurn(snapshot.BufferedEvents);
            }

            foreach (var env in snapshot.BufferedEvents)
            {
                Apply(runtime, env.ProcessGeneration, env.Event);
            }
        }

        if (runtime is Nomad.Core.Runtime.Daemon.DaemonSessionRuntime daemonRuntime)
        {
            daemonRuntime.CompleteAttach();
        }

        foreach (var pending in snapshot.PendingPermissions)
        {
            var alreadyShown = Items.OfType<PermissionItem>().Any(i => i.Request.RequestId == pending.RequestId && !i.IsAnswered);
            if (!alreadyShown)
            {
                var card = QuestionItem.CanShow(pending)
                    ? new QuestionItem(pending, Folder, Answer)
                    : new PermissionItem(pending, Folder, Answer);
                Items.Add(card);
                PendingPermission = card;
            }
        }

        _main.OnAliveChanged(this);
        ContentChanged?.Invoke();
    }

    /// <summary>
    /// Removes partially flushed items belonging to the current in-flight turn from <see cref="Items"/>
    /// before replaying the daemon's complete turn buffer, avoiding duplicate text or tool groups.
    /// Verifies that the items after the matching prompt actually overlap with the buffered turn so an
    /// earlier completed turn with identical prompt text is never erased.
    /// </summary>
    private void TrimPartialInFlightTurn(IReadOnlyList<SessionEventEnvelope> buffered)
    {
        var turnStart = buffered.Select(e => e.Event).OfType<TurnStartedEvent>().FirstOrDefault();
        var remoteStart = buffered.Select(e => e.Event).OfType<RemotePromptEvent>().FirstOrDefault();
        var promptText = remoteStart?.Text ?? turnStart?.Prompt;
        if (promptText is null)
        {
            return;
        }

        var lastUserIndex = -1;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] is UserMessageItem { IsSteered: false })
            {
                lastUserIndex = i;
                break;
            }
        }

        if (lastUserIndex < 0)
        {
            return;
        }

        var lastUser = (UserMessageItem)Items[lastUserIndex];
        var (expectedText, _) = AttachedFiles.Split(promptText);
        if (!string.Equals(lastUser.Text.Trim(), expectedText.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        var trimStartIndex = remoteStart is not null ? lastUserIndex : lastUserIndex + 1;
        if (lastUserIndex < Items.Count - 1 && !HasOverlapWithBufferedTurn(lastUserIndex + 1, buffered))
        {
            return;
        }

        for (var i = Items.Count - 1; i >= trimStartIndex; i--)
        {
            var removed = Items[i];
            Items.RemoveAt(i);
            if (removed is ToolGroupItem group)
            {
                foreach (var call in group.Calls)
                {
                    _calls.Remove(call.ToolUseId);
                    _groupOfCall.Remove(call.ToolUseId);
                }
            }
            else if (removed is WorkflowRunItem workflow)
            {
                _workflowByCall.Remove(workflow.ToolUseId);
                Workflows.Remove(workflow);
            }
        }

        _blocks.Clear();
        _openGroup = null;
    }

    private bool HasOverlapWithBufferedTurn(int startIndex, IReadOnlyList<SessionEventEnvelope> buffered)
    {
        var bufferedToolIds = new HashSet<string>(StringComparer.Ordinal);
        var bufferedText = new System.Text.StringBuilder();
        foreach (var env in buffered)
        {
            switch (env.Event)
            {
                case ToolCallEvent call:
                    bufferedToolIds.Add(call.ToolUseId);
                    break;
                case BlockStartedEvent { ToolUseId: { } id }:
                    bufferedToolIds.Add(id);
                    break;
                case TextDeltaEvent delta:
                    bufferedText.Append(delta.Text);
                    break;
                case BlockCompletedEvent { Kind: AgentBlockKind.Text, Text: { } text }:
                    bufferedText.Append(text);
                    break;
            }
        }

        var allBufferedText = bufferedText.ToString();
        for (var i = startIndex; i < Items.Count; i++)
        {
            switch (Items[i])
            {
                case ToolGroupItem group when group.Calls.Any(c => bufferedToolIds.Contains(c.ToolUseId)):
                    return true;
                case WorkflowRunItem wf when bufferedToolIds.Contains(wf.ToolUseId):
                    return true;
                case AssistantTextItem text when !string.IsNullOrWhiteSpace(text.Text)
                    && allBufferedText.Contains(text.Text.Trim(), StringComparison.Ordinal):
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Detaches the desktop view model from an external daemon runtime on window close without
    /// stopping the underlying agent process.
    /// </summary>
    public void DetachFromExternalHost()
    {
        if (_backend is ISessionRuntime runtime)
        {
            DetachRuntime(runtime);
            _backend = null;
            ForgetBridgeProcess();
            DetachRelay();
        }
    }

    public async Task ShutdownAsync(bool cancelFolderMove = true)
    {
        if (cancelFolderMove)
        {
            _stopRequested = true;
            _pendingFolderMove = null;
            RefreshSteerHints();
            _cancelFolderMove = _movingFolder;
        }

        if (_backend is ISessionRuntime runtime)
        {
            DetachRuntime(runtime);
            _backend = null;
            ForgetBridgeProcess();
            DetachRelay();
            await _main.SessionHost.RemoveAsync(ChatKey);
        }
        else if (_backend is not null)
        {
            var b = _backend;
            _backend = null;
            ForgetBridgeProcess();
            DetachRelay();
            await b.DisposeAsync();
        }
        else
        {
            await _main.SessionHost.RemoveAsync(ChatKey);
        }
    }

    // ------------------------------------------------------------------ rewind and fork

    /// <summary>
    /// Rewind to just before <paramref name="message"/>: the transcript from it on goes, its text goes
    /// back into the composer, and the next prompt continues the session from the record before it
    /// (<c>--resume-session-at</c>). Files Claude changed are left as they are.
    /// </summary>
    public async Task RewindAsync(UserMessageItem message)
    {
        var index = Items.IndexOf(message);
        if (IsTurnRunning || index < 0 || message.Uuid is null)
        {
            return;
        }

        var parent = message.ParentUuid ?? await ParentInTranscriptAsync(message.Uuid);
        await ShutdownAsync();
        _main.OnAliveChanged(this);

        if (parent is null)
        {
            // The first message: nothing before it to keep, so the next prompt starts a new session.
            _replaces = SessionId ?? _replaces;
            SessionId = null;
            _resumeAt = null;
        }
        else
        {
            _resumeAt = parent;
        }

        while (Items.Count > index)
        {
            Items.RemoveAt(Items.Count - 1);
        }

        _heldSuggestions.Clear();
        _openGroup = null;
        _unseen = null;
        ComposerText = message.Text;
        AddAttachments(message.Files);
        ContentChanged?.Invoke();
    }

    /// <summary>Starts this (new) session as a fork of <paramref name="sessionId"/>, cut after <paramref name="resumeAt"/>.</summary>
    public void PrepareFork(string sessionId, string? resumeAt, IEnumerable<TranscriptItem> items)
    {
        _forkFrom = sessionId;
        LoadAdditionalFolders(sessionId);
        _resumeAt = resumeAt;
        foreach (var item in items)
        {
            Items.Add(item);
        }
    }

    /// <summary>The record before <paramref name="uuid"/> in this session's transcript.</summary>
    public string? ParentInTranscript(string uuid) =>
        SessionId is { } id && _main.Store.FindTranscript(id) is { } file ? SessionStore.ParentOf(file, uuid) : null;

    /// <summary>Finds the record before <paramref name="uuid"/> off the UI thread so large transcripts do not stall.</summary>
    public Task<string?> ParentInTranscriptAsync(string uuid) =>
        SessionId is { } id && _main.Store.FindTranscript(id) is { } file
            ? Task.Run(() => SessionStore.ParentOf(file, uuid))
            : Task.FromResult<string?>(null);

    /// <summary>Refreshes the time of every prompt and reply ("14:32" becomes "yesterday 14:32").</summary>
    public void TickClock()
    {
        foreach (var message in Items.OfType<UserMessageItem>())
        {
            message.Tick();
        }

        foreach (var reply in Items.OfType<AssistantTextItem>().Where(r => r.EndsResponse))
        {
            reply.Tick();
        }
    }

    /// <summary>Starts the CLI process (resuming the session) without sending a prompt.</summary>
    public async Task WakeAsync()
    {
        if (IsPhoneSession)
        {
            return; // Its process belongs to the phone.
        }

        try
        {
            await EnsureBackendAsync();
        }
        catch (Exception ex)
        {
            Items.Add(new ErrorItem(ex.Message));
            ContentChanged?.Invoke();
        }
    }

    /// <summary>Ends the CLI process to free its memory; the next prompt resumes the session.</summary>
    public async Task SleepAsync()
    {
        if (IsTurnRunning)
        {
            return;
        }

        await ShutdownAsync();
        _main.OnAliveChanged(this);
    }

    private void Apply(IAgentBackend source, long generation, AgentEvent e)
    {
        if (!ReferenceEquals(source, _backend)
            || (source is ISessionRuntime runtime && runtime.ProcessGeneration != generation))
        {
            return; // A replaced process still draining.
        }

        LastActivityUtc = DateTime.UtcNow;

        // Anything back from Claude Code after a prompt means it picked the prompt up.
        if (_unseen is { } sent)
        {
            sent.IsSeen = true;
            _unseen = null;
        }

        switch (e)
        {
            case HookContextEvent hook:
                AddHookContext(hook.Text, hook.PromptUuid);
                break;
            case SessionStartedEvent s:
                if (!string.IsNullOrEmpty(s.SessionId) && s.SessionId != SessionId)
                {
                    // A known session taking another id leaves its old row behind: noted, to trace duplicated rows.
                    if (SessionId is { } previous)
                    {
                        AnomalyLog.Write($"Session \"{Title}\" changed id {previous} -> {s.SessionId} (from {source.GetType().Name}, fork from {_forkFrom ?? "-"})");
                    }

                    SessionId = s.SessionId;
                    RememberAdditionalFolders();
                    _main.OnSessionIdentified(this, _replaces);
                    _replaces = null;
                    RememberBridge();
                }

                if (!string.IsNullOrEmpty(s.PermissionMode) && !_suppressModeSync)
                {
                    PermissionMode = s.PermissionMode;
                }

                if (s.McpServers is { } servers)
                {
                    _connectorsFromCli = true;
                    SetConnectors(servers.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase));
                }

                break;

            case WorkflowSettingsEvent workflows:
                _main.UltracodeAvailable = workflows.UltracodeAvailable;
                Ultracode |= workflows.Ultracode;
                break;

            case AccountInfoEvent a:
                _main.OnAccountInfo(Backend, a);
                if (a.Commands is { Count: > 0 } commands)
                {
                    _main.OnSlashCommands(commands);
                }

                break;

            case TurnStartedEvent started:
                _turnPrompt = started.Prompt;
                _stopRequested = false;
                RefreshSteerHints();
                IsTurnRunning = true;
                State = AgentState.Running;
                _turnToolCount = 0;
                break;

            case TurnResumedEvent:
                _turnPrompt = null; // Claude Code went on by itself: a background task's notice.
                _stopRequested = false;
                RefreshSteerHints();
                IsTurnRunning = true;
                State = AgentState.Running;
                _turnToolCount = 0;
                _main.OnSessionActivity(this);
                break;

            case RelayPromptEvent relayed:
                ShowRelayedPrompt(relayed);
                break;

            case PromptTakenEvent taken when _steered.Remove(taken.Uuid, out var steered):
                _steeredInput.Remove(taken.Uuid);
                _waitingPrompts.Remove(taken.Uuid);
                steered.IsSeen = true;
                break;

            case RelayAnsweredEvent answered:
                OnRelayAnswered(answered);
                break;

            case RelayContextEvent context:
                ShowRelayedContext(context);
                break;

            case RemotePromptEvent remote:
                _stopRequested = false;
                RefreshSteerHints();
                CloseGroup();

                // A background task's end, which the CLI hands to Claude in the user's place: a notice, not a prompt.
                if (TaskNotification.TryParse(remote.Text, out var summary))
                {
                    if (!TaskNotification.IsInterimMonitorEvent(remote.Text))
                    {
                        FinishTask(TaskNotification.ToolUseId(remote.Text), TaskNotification.TaskId(remote.Text), TaskNotification.Status(remote.Text), summary);
                    }
                }
                else
                {
                    if (IsNew)
                    {
                        Title = SessionTitles.Shorten(remote.Text);
                        IsNew = false;
                    }

                    Items.Add(new UserMessageItem(remote.Text, remote.Uuid, DateTime.UtcNow, seen: true) { IsRemote = true });
                }

                IsTurnRunning = true;
                State = AgentState.Running;
                HasRun = true;
                _turnToolCount = 0;
                ContentChanged?.Invoke();
                _main.OnSessionActivity(this);
                break;

            case PromptSuggestionEvent suggestion when !IsTurnRunning && _main.Settings.PromptSuggestions:
                if (ComposerText.Length == 0)
                {
                    Suggestion = suggestion.Text;
                }
                else
                {
                    _shelvedSuggestion = suggestion.Text; // Shown if what is typed is erased.
                }

                break;

            case CommandOutputEvent command:
                CloseGroup();
                Items.Add(new NoticeItem(command.Text));
                ContentChanged?.Invoke();
                break;

            case ContextUsageEvent usage:
                SetContext(usage.Tokens);
                break;

            case ContextCompactedEvent:
                ContextTokens = 0;
                ContextFraction = 0;
                break;

            case RemoteControlStateEvent bridge:
                RemoteControlState = bridge.State;
                break;

            case TaskStartedEvent taskStarted:
                NoteTaskStarted(taskStarted);
                break;

            case SubagentStateEvent subagent:
                ApplySubagentState(subagent);
                break;

            case WorkflowStartedEvent started:
                var startedRun = started.ToolUseId is { } startedCall ? WorkflowFor(startedCall) : null;
                if (startedRun is not null)
                {
                    startedRun.TaskId = started.TaskId;
                    startedRun.SetScript(started.Script, started.Name, started.Description);
                }

                break;

            case WorkflowProgressEvent progress when WorkflowOf(progress.TaskId, progress.ToolUseId) is { IsRunning: true } progressed:
                progressed.Apply(progress.Progress, progress.Tokens, progress.ToolUses, progress.DurationMs);
                break;

            case TaskUpdatedEvent { Status: not ("running" or "pending") } updated when WorkflowOf(updated.TaskId, null) is { IsRunning: true } endedRun:
                _ = FinishWorkflowAsync(endedRun, updated.Status);
                break;

            case TaskNotificationEvent ended:
                CloseGroup();
                FinishNotifiedTask(ended);
                ContentChanged?.Invoke();
                break;

            case ForegroundTaskEndedEvent ended:
                FinishUncalledSubagent(ended);
                break;

            case BlockStartedEvent b when b.ParentToolUseId is null:
                StartBlock(b);
                break;

            case TextDeltaEvent t when t.ParentToolUseId is null:
                if (GetOrCreateBlock(t.MessageId, t.Index, AgentBlockKind.Text) is AssistantTextItem text)
                {
                    text.Text += t.Text;
                    ContentChanged?.Invoke();
                }

                break;

            case ThinkingDeltaEvent t when t.ParentToolUseId is null:
                if (GetOrCreateBlock(t.MessageId, t.Index, AgentBlockKind.Thinking) is ThinkingItem thinking)
                {
                    thinking.Text += t.Text;
                    if (thinking.IsNarration)
                    {
                        // It has text now, so the next tool call starts a group after it.
                        if (thinking.HasText) CloseGroupBefore(thinking);

                        ContentChanged?.Invoke();
                    }
                }

                break;

            case BlockCompletedEvent c when c.ParentToolUseId is null:
                CompleteBlock(c);
                if (c.Kind == AgentBlockKind.Text && c.Text is { } said)
                {
                    _main.OnGitHubLinksMentioned(this, said);
                }

                break;

            case ToolCallEvent call when call.ParentToolUseId is null:
                var item = _calls.TryGetValue(call.ToolUseId, out var existing) ? existing : AddCall(call.ToolUseId, call.Name);
                item.SetInput(call.Input);
                _groupOfCall[call.ToolUseId].Refresh();
                if (ToolText.CategoryOf(call.Name) == ToolCategory.Agent)
                {
                    StartSubagent(call.ToolUseId, call.Input, call.IsSubagentLaunch);
                }
                else if (call.Name == "Monitor"
                    || (call.Input.ValueKind == System.Text.Json.JsonValueKind.Object
                        && call.Input.TryGetProperty("run_in_background", out var bg) && bg.ValueKind == System.Text.Json.JsonValueKind.True))
                {
                    StartBackgroundTask(call.ToolUseId, call.Name, call.Input);
                }
                else if (!IsClaudeCode && (call.IsShellCommand || call.Name is "Bash" or "PowerShell"))
                {
                    StartBackgroundTask(call.ToolUseId, call.Name, call.Input, isForeground: true);
                }

                break;

            case ToolResultEvent r when r.ParentToolUseId is null:
                _foregroundShells.Remove(r.ToolUseId);
                // A foreground command this chat moved to the background runs on, shown as one (its id from the launch line).
                // Only with that line: a command that finished before the move took effect returns its output instead, and
                // listed as running it would never end (no notification comes for it), leaving a stale waiting row.
                if (_movedShells.Remove(r.ToolUseId) && !r.IsError && !_backgroundTaskById.ContainsKey(r.ToolUseId)
                    && _calls.TryGetValue(r.ToolUseId, out var moved) && TaskNotification.LaunchedTaskId(r.Text) is { } movedId)
                {
                    StartBackgroundTask(r.ToolUseId, moved.Name, moved.Input, taskId: movedId);
                    OnBackgroundTasksRunningChanged();
                }

                CompleteCall(r.ToolUseId, r.IsError, r.Text, r.Structured, r.Images);

                _main.OnGitHubLinksMentioned(this, r.Text);

                // A background (async) subagent's call returns at once; it ends with a task notification later.
                if (_subagentById.TryGetValue(r.ToolUseId, out var finished))
                {
                    if (!r.IsError && (finished.IsBackground || finished.ReportsLaunchOnly || IsAsyncLaunch(r.Text)))
                    {
                        if (finished.IsRunning) finished.MarkBackground();
                    }
                    else
                    {
                        finished.Finish(r.IsError, r.Text);
                    }
                }
                else if (_activeTimers.Remove(r.ToolUseId))
                {
                    UpdateAwaiting();
                }
                else if (_backgroundTaskById.TryGetValue(r.ToolUseId, out var task))
                {
                    // Foreground or Antigravity-promoted commands end on their tool result; Claude's return an ID at launch.
                    if (task.IsForeground || task.CompletesOnResult)
                    {
                        task.Finish(r.IsError, r.IsError ? ToolText.FirstLine(r.Text) : null);
                    }
                    else if (r.IsError)
                    {
                        task.Finish(failed: true, ToolText.FirstLine(r.Text));
                    }
                    else
                    {
                        task.TaskId = TaskNotification.LaunchedTaskId(r.Text) ?? task.TaskId;
                    }
                }

                ContentChanged?.Invoke();
                break;

            case not null when HandleSubagentEvent(e):
                break;

            case PermissionRequestedEvent p:
                var card = QuestionItem.CanShow(p.Request)
                    ? new QuestionItem(p.Request, Folder, Answer)
                    : new PermissionItem(p.Request, Folder, Answer);
                Items.Add(card);
                PendingPermission = card;
                ContentChanged?.Invoke();
                _main.OnPermissionRequested(this);
                break;

            case FolderMoveApprovedEvent move when !_stopRequested:
                _pendingFolderMove = move.Path;
                RefreshSteerHints();
                break;

            case PermissionCancelledEvent pc:
                foreach (var pending in Items.OfType<PermissionItem>().Where(i => i.Request.RequestId == pc.RequestId && !i.IsAnswered))
                {
                    pending.MarkAnswered($"{pending.Request.DisplayName ?? pending.Request.ToolName} request withdrawn");
                }

                PendingPermission = Items.OfType<PermissionItem>().LastOrDefault(i => !i.IsAnswered);
                break;

            case PermissionModeChangedEvent m when !_suppressModeSync:
                PermissionMode = m.Mode;
                break;

            case TurnCompletedEvent done:
                CompleteTurn(done.Result);
                break;

            case AgentErrorEvent err:
                Items.Add(new ErrorItem(err.Message));
                ContentChanged?.Invoke();
                break;

            case ProcessExitedEvent x:
                // Sent into the turn but never taken in: not lost, they wait in the queue (in the order they were sent).
                var untaken = _steered.Where(s => _steeredInput.ContainsKey(s.Key)).OrderBy(s => Items.IndexOf(s.Value)).ToList();
                foreach (var (steeredUuid, steeredMessage) in untaken)
                {
                    var input = _steeredInput[steeredUuid];
                    Items.Remove(steeredMessage);
                    Queue(input.Text, input.Attachments, input.From);
                }

                _steered.Clear();
                _steeredInput.Clear();
                _foregroundShells.Clear();
                _movedShells.Clear();
                _waitingPrompts.Clear();

                // After a Stop they wait for Send now, as queued prompts do.
                if (untaken.Count > 0 && !x.Expected)
                {
                    Dispatcher.UIThread.Post(() => _ = SendQueuedAsync());
                }

                if (!x.Expected && x.ExitCode != 0 && !IsTurnRunning)
                {
                    var message = string.IsNullOrWhiteSpace(x.StderrTail)
                        ? $"{BackendName} exited (code {x.ExitCode})."
                        : $"{BackendName} exited (code {x.ExitCode}):\n{x.StderrTail}";
                    Items.Add(new ErrorItem(message));
                    ContentChanged?.Invoke();
                }

                if (_backend is ISessionRuntime exitedRuntime)
                {
                    DetachRuntime(exitedRuntime);
                }

                _backend = null;
                ForgetBridgeProcess();
                _activeTimers.Clear();
                FinishSubagents(includingBackground: true);
                FinishBackgroundTasks();
                FinishWorkflows();
                UpdateAwaiting();
                _main.OnAliveChanged(this);
                _main.ReassertTitle(this);
                break;
        }
    }

    private void StartBlock(BlockStartedEvent b)
    {
        switch (b.Kind)
        {
            case AgentBlockKind.Text:
            case AgentBlockKind.Thinking:
                GetOrCreateBlock(b.MessageId, b.Index, b.Kind);
                break;
            case AgentBlockKind.ToolUse when b.ToolUseId is not null:
                if (!_calls.ContainsKey(b.ToolUseId))
                {
                    AddCall(b.ToolUseId, b.ToolName ?? "tool");
                    ContentChanged?.Invoke();
                }

                break;
        }
    }

    private TranscriptItem? GetOrCreateBlock(string messageId, int index, AgentBlockKind kind)
    {
        if (_blocks.TryGetValue((messageId, index), out var existing))
        {
            return existing;
        }

        TranscriptItem item;
        if (kind == AgentBlockKind.Thinking)
        {
            item = new ThinkingItem(messageId, index, "", streaming: true, NarratesInThinking);
            AddThinking((ThinkingItem)item);
        }
        else
        {
            CloseGroup();
            item = new AssistantTextItem(messageId, index, "", streaming: true) { WrittenUtc = DateTime.UtcNow };
            Items.Add(item);
        }

        _blocks[(messageId, index)] = item;
        ContentChanged?.Invoke();
        return item;
    }

    /// <summary>
    /// As in the desktop app, only text ends an activity group: thinking joins the open group, or stands as its
    /// own line until a tool call opens a group and takes it in (<see cref="AddCall"/>).
    /// </summary>
    private void AddThinking(ThinkingItem thinking)
    {
        if (thinking.IsNarration)
        {
            // Written out like text, so like text it ends the group: once it has any. An empty block is dropped when it
            // completes, and must not split the group it came between.
            if (thinking.HasText) CloseGroup();

            Items.Add(thinking);
        }
        else if (_openGroup is not null && Items.Contains(_openGroup))
        {
            _openGroup.AddThinking(thinking);
        }
        else
        {
            Items.Add(thinking);
        }
    }

    private void RemoveThinking(ThinkingItem thinking)
    {
        if (!Items.Remove(thinking))
        {
            foreach (var group in Items.OfType<ToolGroupItem>())
            {
                group.RemoveThinking(thinking);
            }
        }
    }

    private void CompleteBlock(BlockCompletedEvent c)
    {
        switch (c.Kind)
        {
            case AgentBlockKind.Text:
                if (GetOrCreateBlock(c.MessageId, c.Index, AgentBlockKind.Text) is AssistantTextItem text)
                {
                    if (c.Text is not null && c.Text != text.Text)
                    {
                        text.Text = c.Text;
                    }

                    text.IsStreaming = false;
                    if (string.IsNullOrWhiteSpace(text.Text))
                    {
                        Items.Remove(text);
                    }

                    ContentChanged?.Invoke();
                }

                break;
            case AgentBlockKind.Thinking:
                if (GetOrCreateBlock(c.MessageId, c.Index, AgentBlockKind.Thinking) is ThinkingItem thinking)
                {
                    if (!string.IsNullOrEmpty(c.Text))
                    {
                        thinking.Text = c.Text;
                    }

                    thinking.IsStreaming = false;
                    if (!thinking.HasText)
                    {
                        // Redacted / omitted thinking: nothing to expand, so no line at all.
                        RemoveThinking(thinking);
                    }
                    else if (thinking.IsNarration)
                    {
                        // Its text may come only now, with no deltas: the next tool call starts a group after it all the same.
                        CloseGroupBefore(thinking);
                    }
                }

                break;
        }
    }

    private ToolCallItem AddCall(string toolUseId, string name)
    {
        if (_calls.TryGetValue(toolUseId, out var existing))
        {
            return existing;
        }

        if (_openGroup is null || !Items.Contains(_openGroup))
        {
            // The thinking lines just before it become part of the group.
            _openGroup = new ToolGroupItem();
            var thoughts = new List<ThinkingItem>();
            while (Items.Count > 0 && Items[^1] is ThinkingItem { IsNarration: false } thinking)
            {
                thoughts.Insert(0, thinking);
                Items.RemoveAt(Items.Count - 1);
            }

            foreach (var thinking in thoughts)
            {
                _openGroup.AddThinking(thinking);
            }

            Items.Add(_openGroup);
        }

        var call = new ToolCallItem(toolUseId, name, Folder) { Status = ToolStatus.Running };
        _openGroup.AddCall(call);
        _calls[toolUseId] = call;
        _groupOfCall[toolUseId] = _openGroup;
        _turnToolCount++;
        if (!_deferGroupRefresh) _openGroup.Refresh();
        return call;
    }

    private void CompleteCall(string toolUseId, bool isError, string text, System.Text.Json.JsonElement structured, IReadOnlyList<string>? images = null)
    {
        if (!_calls.TryGetValue(toolUseId, out var call))
        {
            return;
        }

        call.Status = isError ? ToolStatus.Failed : ToolStatus.Done;
        call.ResultText = text.Length > MaxResultChars ? text[..MaxResultChars] + "\n…" : text;
        (call.Added, call.Removed) = isError ? (0, 0) : ToolText.DiffStat(call.Name, structured);
        if (!_deferGroupRefresh) _groupOfCall[toolUseId].Refresh();

        if (images is { Count: > 0 })
        {
            CloseGroup();
            Items.Add(new AssistantImagesItem(images));
        }

        // Files sent to the user show in the transcript itself, after the activity line (which the next tool reopens).
        if (call.Name == "SendUserFile" && !isError && new SentFilesItem(call.Input, call.Cwd) is { IsEmpty: false } sent)
        {
            CloseGroup();
            Items.Add(sent);
        }
        else if (!isError && IsNomadTool(call.Name, Nomad.Core.Agents.AgentTools.SendFileName))
        {
            // Nomad's send_file, from another agent: shown when it ran, and here again when the transcript loads later.
            if (SentCopy(toolUseId, call, text) is { } kept)
            {
                CloseGroup();
                Items.Add(new SentFilesItem([kept], InputText(call.Input, "caption")));
            }
        }
        else if (!isError && IsNomadTool(call.Name, Nomad.Core.Agents.AgentTools.NotifyName) &&
            InputText(call.Input, "title") is { } noteTitle && InputText(call.Input, "message") is { } noteMessage)
        {
            if (!_shownByTools.Remove("note:" + noteTitle + "\n" + noteMessage))
            {
                CloseGroup();
                Items.Add(new NoticeItem(NotificationLine(noteTitle, noteMessage)));
            }
        }
        else if (call.Name == "Artifact" && !isError && ArtifactItem.From(call.Input, call.Cwd, text) is { } artifact)
        {
            CloseGroup();
            Items.Add(artifact);
        }
        else if (call.Name == NewChatToolName && !isError && NewChatItem.From(call.Input, toolUseId, StartSuggestedChat) is { } suggestion)
        {
            HoldSuggestion(suggestion);
        }
        else if (call.Name == "Workflow" && !isError && WorkflowLaunch.Parse(text) is { } launch)
        {
            WorkflowFor(toolUseId).SetLaunch(launch);
        }
        else if (call.Name is "EnterWorktree" or "ExitWorktree" && !isError)
        {
            _ = FollowMoveAsync();
        }
    }

    #region Suggested chats

    /// <summary>
    /// Cards for the chats Claude suggested during the running turn: they show below its reply once it ends, not in the middle of it.
    /// </summary>
    private readonly List<NewChatItem> _heldSuggestions = [];

    /// <summary>
    /// Keeps a suggestion's card for the end of its turn.
    /// </summary>
    private void HoldSuggestion(NewChatItem suggestion)
    {
        suggestion.StartedSessionId = _main.Settings.SuggestedChats.GetValueOrDefault(suggestion.ToolUseId);
        _heldSuggestions.Add(suggestion);
    }

    /// <summary>
    /// Adds the cards held for a turn that has ended, below everything it showed.
    /// </summary>
    private void ShowHeldSuggestions()
    {
        if (_heldSuggestions.Count == 0) return;

        CloseGroup();
        foreach (var suggestion in _heldSuggestions)
        {
            Items.Add(suggestion);
        }

        _heldSuggestions.Clear();
    }

    /// <summary>
    /// A suggested side task's Start chat: a chat of its own starts on the task's prompt at once, in the background, listed under
    /// this one; once started, the card's button opens it (while it is still listed).
    /// </summary>
    private void StartSuggestedChat(NewChatItem suggestion)
    {
        if (suggestion.Started is { } started)
        {
            _main.ShowSession(started);
            return;
        }

        if (suggestion.StartedSessionId is { } id && _main.OpenListedSession(id)) return;

        suggestion.StartedSessionId = null;
        suggestion.Started = _main.StartForkedSession(this, suggestion.Prompt, suggestion.ToolUseId);
    }

    #endregion

    /// <summary>
    /// Adds <paramref name="text"/> to what is typed and brings the chat's composer up to send it.
    /// </summary>
    public void AddToComposer(string text)
    {
        ComposerText = string.IsNullOrWhiteSpace(ComposerText) ? text : ComposerText.TrimEnd() + "\n\n" + text;
        IsFilesView = false;
        ComposerEndRequested?.Invoke();
    }

    /// <summary>
    /// EnterWorktree or ExitWorktree just moved the chat: the move shows now, before Claude's reply, not at the next git
    /// check. Its transcript may lag the tool's result a little, so it looks a few times.
    /// </summary>
    private async Task FollowMoveAsync()
    {
        var before = WorkFolder;
        for (var i = 0; i < 10 && WorkFolder == before; i++)
        {
            await RefreshGitAsync();
            if (WorkFolder == before)
            {
                await Task.Delay(200);
            }
        }
    }

    private void FinishOpenCalls()
    {
        foreach (var call in _calls.Values.Where(c => c.Status == ToolStatus.Running))
        {
            call.Status = ToolStatus.Done;
            _groupOfCall[call.ToolUseId].Refresh();
        }
    }

    private void CloseGroup() => _openGroup = null;

    /// <summary>
    /// Ends the open group if it stands before <paramref name="item"/>, so the next tool call starts a group after the item; a
    /// group opened after it stays open.
    /// </summary>
    private void CloseGroupBefore(TranscriptItem item)
    {
        if (_openGroup is null) return;

        if (Items.IndexOf(_openGroup) < Items.IndexOf(item)) CloseGroup();
    }

    #region Agent tools (send_file, notify)

    /// <summary>
    /// What <see cref="ShowNotification"/> put in the transcript while the tool ran, so its result arriving afterwards does not show
    /// it twice.
    /// </summary>
    private readonly HashSet<string> _shownByTools = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The kept copies <see cref="ShowSentFile"/> showed while their calls ran, oldest first, until each call's result pairs it with
    /// the call.
    /// </summary>
    private readonly List<string> _shownFiles = [];

    /// <summary>
    /// The cancellation behind <see cref="AgentToolsStopped"/>, replaced each time the user stops a turn.
    /// </summary>
    private CancellationTokenSource _agentToolsStop = new();

    /// <summary>
    /// Cancelled when the user stops this chat's turn, which stops a command Nomad's run_on_desktop is running for it.
    /// </summary>
    internal CancellationToken AgentToolsStopped => _agentToolsStop.Token;

    /// <summary>
    /// Stops what Nomad's agent tools are running for this chat.
    /// </summary>
    private void StopAgentTools()
    {
        var stopped = Interlocked.Exchange(ref _agentToolsStop, new CancellationTokenSource());
        stopped.Cancel();
        stopped.Dispose();
    }

    /// <summary>
    /// Shows a file Nomad's send_file kept for the user, as its call runs.
    /// </summary>
    internal void ShowSentFile(string path, string? caption)
    {
        CloseGroup();
        _shownFiles.Add(path);
        Items.Add(new SentFilesItem([path], caption));
        CloseGroup();
    }

    /// <summary>
    /// The kept copy a send_file call sent, to show now; null when it showed already as the call ran, or is gone. The copy is the one
    /// its result names (Codex keeps results), else the one shown while it ran, and that pairing is recorded by the call's id, so a
    /// transcript loaded later (Antigravity keeps no results) finds exactly that copy again.
    /// </summary>
    private string? SentCopy(string toolUseId, ToolCallItem call, string result)
    {
        var kept = KeptFile(result);
        var shown = kept is not null
            ? _shownFiles.FindIndex(f => string.Equals(f, kept, StringComparison.OrdinalIgnoreCase))
            : InputText(call.Input, "path") is { } given
                ? _shownFiles.FindIndex(f => string.Equals(Path.GetFileName(f), Path.GetFileName(given), StringComparison.OrdinalIgnoreCase))
                : _shownFiles.Count == 1 ? 0 : -1;
        if (shown >= 0)
        {
            kept = _shownFiles[shown];
            _shownFiles.RemoveAt(shown);
        }

        if (SessionId is { } session)
        {
            if (kept is not null)
            {
                Nomad.Core.Agents.SentFileIndex.Record(session, toolUseId, kept);
            }
            else
            {
                kept = Nomad.Core.Agents.SentFileIndex.Find(session, toolUseId);
            }
        }

        return shown < 0 && kept is not null && File.Exists(kept) ? kept : null;
    }

    /// <summary>
    /// Whether a call is one of Nomad's own agent tools, as Codex (<c>mcp__nomad_chats__send_file</c>) or Antigravity
    /// (<c>Run mcp_nomad_chats_send_file</c>) names it.
    /// </summary>
    private static bool IsNomadTool(string name, string tool) =>
        name.EndsWith(Nomad.Core.Agents.ChatBridge.ServerName + "__" + tool, StringComparison.Ordinal) ||
        name.EndsWith(Nomad.Core.Agents.ChatBridge.ServerName + "_" + tool, StringComparison.Ordinal);

    /// <summary>
    /// Shows a notification's line, as Nomad's notify runs.
    /// </summary>
    internal void ShowNotification(string title, string message)
    {
        CloseGroup();
        _shownByTools.Add("note:" + title + "\n" + message);
        Items.Add(new NoticeItem(NotificationLine(title, message)));
    }

    /// <summary>
    /// A notification as the transcript (and the phone) shows it.
    /// </summary>
    private static string NotificationLine(string title, string message) => $"Notification: {title}. {message}";

    /// <summary>
    /// The kept copy a send_file result names, when it is one in Nomad's kept folder; null otherwise.
    /// </summary>
    private static string? KeptFile(string result)
    {
        var at = result.IndexOf(Nomad.Core.Agents.AgentTools.KeptMarker, StringComparison.Ordinal);
        if (at < 0) return null;

        var path = result[(at + Nomad.Core.Agents.AgentTools.KeptMarker.Length)..].Split('\n')[0].Trim();
        var root = Path.GetFullPath(Path.Combine(Nomad.Core.Agents.AgentTools.KeptRoot, "sent")) + Path.DirectorySeparatorChar;
        try
        {
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(path) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// A string argument of a tool call's input, trimmed; null when missing or empty.
    /// </summary>
    private static string? InputText(System.Text.Json.JsonElement input, string name) =>
        input.ValueKind == System.Text.Json.JsonValueKind.Object && input.TryGetProperty(name, out var value) &&
        value.ValueKind == System.Text.Json.JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    #endregion

    /// <summary>Marks each finished turn's last text as its response (the one with a Copy button).</summary>
    private void MarkResponseEnds()
    {
        AssistantTextItem? last = null;
        foreach (var item in Items)
        {
            switch (item)
            {
                case AssistantTextItem text:
                    if (last is not null)
                    {
                        last.EndsResponse = false;
                    }

                    last = text;
                    break;
                case UserMessageItem when last is not null:
                    last.EndsResponse = true;
                    last = null;
                    break;
            }
        }

        if (last is not null)
        {
            last.EndsResponse = !IsTurnRunning;
        }
    }

    private void CompleteTurn(TurnResult result)
    {
        IsTurnRunning = false;
        _waitingPrompts.Clear(); // Read by now, or carried into a turn of their own: nothing to move a command aside for.
        foreach (var task in _backgroundTaskById.Values.Where(task => task.IsForeground && task.IsRunning).ToList())
            task.Finish(result.IsError, null, stopped: result.Interrupted);

        FinishSubagents(includingBackground: false);
        foreach (var block in _blocks.Values)
        {
            switch (block)
            {
                case AssistantTextItem { IsStreaming: true } t:
                    t.IsStreaming = false;
                    break;
                case ThinkingItem { IsStreaming: true } th:
                    th.IsStreaming = false;
                    if (!th.HasText)
                    {
                        RemoveThinking(th);
                    }

                    break;
            }
        }

        _blocks.Clear();
        FinishOpenCalls();
        CloseGroup();

        foreach (var pending in Items.OfType<PermissionItem>().Where(i => !i.IsAnswered))
        {
            pending.MarkAnswered($"{pending.Request.ToolName} request withdrawn");
        }

        PendingPermission = null;
        MarkResponseEnds();
        ShowHeldSuggestions();

        if (result.Interrupted && _pendingFolderMove is null)
        {
            State = AgentState.Interrupted;
            Items.Add(new NoticeItem("Interrupted"));
        }
        else if (result.IsError)
        {
            State = AgentState.Error;
            Items.Add(new ErrorItem(result.ErrorMessage ?? "The turn failed."));
        }
        else
        {
            State = AgentState.Done;
        }

        var parts = new List<string> { ModelName };
        if (result.DurationMs > 0)
        {
            parts.Add("last turn " + Format.Duration(result.DurationMs));
        }

        if (result.OutputTokens > 0)
        {
            parts.Add(Format.Tokens(result.OutputTokens) + " tokens");
        }

        if (_turnToolCount > 0)
        {
            parts.Add(_turnToolCount == 1 ? "1 tool" : $"{_turnToolCount} tools");
        }

        AgentMeta = string.Join(" · ", parts);
        SetContext(result.ContextTokens);

        ContentChanged?.Invoke();
        var turnPrompt = EndTurnForCompaction();
        if (_pendingFolderMove is { } destination)
        {
            _pendingFolderMove = null;
            if (!result.IsError)
            {
                _ = ContinueInFolderAsync(destination);
                return;
            }
        }

        _main.OnTurnCompleted(this);

        // Claude may have edited, committed or switched branches: the git chip and the panel's git state are stale.
        _ = RefreshGitAsync();
        if (_main.IsSidePanelOpen && ReferenceEquals(_main.Current, this))
        {
            RefreshPanel(refresh: true);
        }

        // Queued prompts go out now; after a plain Stop they wait (for "Send now", or the next turn).
        if (Queued.Count > 0 && (!result.Interrupted || _sendQueuedOnStop))
        {
            Dispatcher.UIThread.Post(() => _ = SendQueuedAsync());
        }
        else if (CompactsAtTurnEnd(result, turnPrompt))
        {
            Dispatcher.UIThread.Post(() => _ = CompactAtTurnEndAsync());
        }
    }

    #region Compact at the end of a turn

    /// <summary>
    /// The prompt that started the running turn; null for a turn Claude Code started by itself.
    /// </summary>
    private string? _turnPrompt;

    /// <summary>
    /// The running turn is the /compact this chat sent at a turn's end, so its own end sends none.
    /// </summary>
    private bool _compactingAtTurnEnd;

    /// <summary>
    /// The turn just ended was the /compact sent at a turn's end: the turn before it already called for attention.
    /// </summary>
    internal bool EndedOwnCompact { get; private set; }

    /// <summary>
    /// A prompt the user wrote, as opposed to a slash command, a background task's notice or another chat's message. An empty
    /// one is the user's too: a prompt of images alone.
    /// </summary>
    internal static bool IsUsersOwnPrompt(string prompt)
    {
        var text = prompt.TrimStart();
        return !text.StartsWith('/')
               && !text.StartsWith("<task-notification>", StringComparison.Ordinal)
               && ChatOrigins.Parse(text) is null
               && !text.StartsWith("Message from another chat", StringComparison.Ordinal);
    }

    /// <summary>
    /// Notes at a turn's end whether it was this chat's own /compact and clears what the turn kept for it, on every way out of
    /// the turn; returns the prompt that started it.
    /// </summary>
    private string? EndTurnForCompaction()
    {
        var prompt = _turnPrompt;
        EndedOwnCompact = _compactingAtTurnEnd;
        _turnPrompt = null;
        _compactingAtTurnEnd = false;

        return prompt;
    }

    /// <summary>
    /// Whether the turn just ended calls for /compact now (Settings › Compact at the end of a turn): a Claude Code, Codex or
    /// Antigravity turn that finished normally after a prompt of the user's (not a background task's notice, another chat's
    /// message or a slash command), with nothing queued or waiting and the context at or above the setting's size.
    /// </summary>
    private bool CompactsAtTurnEnd(TurnResult result, string? prompt)
    {
        var settings = _main.Settings;
        if (!settings.CompactAtTurnEnd || CompactSize(settings) is not { } size) return false;

        // A chat watched from another PC is compacted by the PC that runs it, never by the one watching.
        if (IsRelayViewer || IsPhoneSession || EndedOwnCompact) return false;

        var endedNormally = !result.Interrupted && !result.IsError;
        var nothingWaiting = Queued.Count == 0 && PendingPermission is null && _pendingFolderMove is null;
        return endedNormally && nothingWaiting && ContextTokens >= size && prompt is { } text && IsUsersOwnPrompt(text);
    }

    /// <summary>
    /// This chat's agent's size for Compact at the end of a turn; null for an agent it doesn't cover.
    /// </summary>
    private int? CompactSize(NomadSettings settings)
    {
        int? tokens = IsClaudeCode ? settings.CompactAtTurnEndTokens
            : IsCodex ? settings.CompactAtTurnEndCodexTokens
            : IsAntigravity ? settings.CompactAtTurnEndAntigravityTokens
            : null;

        return tokens is { } size
            ? Math.Clamp(size, NomadSettings.MinCompactAtTurnEndTokens, NomadSettings.MaxCompactAtTurnEndTokens)
            : null;
    }

    /// <summary>
    /// Sends /compact after a turn's end, noting it in the chat; a send that fails leaves the next turn's end as usual.
    /// </summary>
    private async Task CompactAtTurnEndAsync()
    {
        // Something may have come in since the turn ended: a prompt typed or queued goes first, and this waits for the next end.
        if (IsTurnRunning || Queued.Count > 0 || CompactSize(_main.Settings) is null) return;

        _compactingAtTurnEnd = true;
        Items.Add(new NoticeItem($"Compacting at the end of the turn: {Format.Tokens(ContextTokens)} in context"));
        if (!await SendPromptAsync("/compact")) _compactingAtTurnEnd = false;
    }

    #endregion

    private string? _pendingFolderMove;
    private bool _movingFolder;
    private bool _cancelFolderMove;
    private bool _stopRequested;

    private async Task ContinueInFolderAsync(string destination)
    {
        _movingFolder = true;
        RefreshSteerHints();
        _cancelFolderMove = false;
        IsTurnRunning = true; // Prompts typed during the move join the queue.
        State = AgentState.Running;
        var previous = Folder;
        var stopped = false;
        try
        {
            if (HasBackgroundWork)
            {
                throw new InvalidOperationException("Stop background tasks before moving this conversation.");
            }

            if (!Directory.Exists(destination))
            {
                throw new DirectoryNotFoundException("The destination folder is no longer available.");
            }

            await ShutdownAsync(cancelFolderMove: false);
            stopped = true;
            if (_cancelFolderMove)
            {
                return;
            }

            Folder = destination;
            WorktreeFrom = null;
            _connectorsFromCli = false;
            await EnsureBackendAsync();
            if (_cancelFolderMove)
            {
                return;
            }

            _main.OnSessionFolderChanged(this);
            if (_main.IsSidePanelOpen)
            {
                RefreshPanel(refresh: true);
            }

            Items.Add(new NoticeItem($"Moved to {destination}"));
            IsTurnRunning = false;
            await SendPromptAsync($"Continue the task in {destination}.");
        }
        catch (Exception ex)
        {
            Folder = previous;
            if (stopped)
            {
                await ShutdownAsync(cancelFolderMove: false);
            }

            IsTurnRunning = false;
            State = AgentState.Error;
            Items.Add(new ErrorItem("Could not move the conversation: " + ex.Message));
            _main.OnTurnCompleted(this);
        }
        finally
        {
            _movingFolder = false;
            RefreshSteerHints();
            if (_cancelFolderMove)
            {
                IsTurnRunning = false;
                State = AgentState.Interrupted;
                _main.OnTurnCompleted(this);
            }

            ContentChanged?.Invoke();
        }
    }

    /// <summary>A card's own buttons answer it here.</summary>
    private void Answer(PermissionItem item, PermissionChoice choice) => _ = AnswerAsync(item, choice);

    /// <summary>
    /// Answers a card. Null once the agent has the answer; otherwise what went wrong (also shown in the chat). The card is
    /// marked answered before this awaits anything, so a caller can read <see cref="PermissionItem.IsAnswered"/> right away.
    /// </summary>
    private async Task<string?> AnswerAsync(PermissionItem item, PermissionChoice choice)
    {
        if (item.IsAnswered)
        {
            return "That request was already answered.";
        }

        if (item.Request.ToolName == "MoveFolder" && choice != PermissionChoice.Deny && HasBackgroundWork)
        {
            const string busy = "Stop background tasks before moving this conversation.";
            Items.Add(new ErrorItem(busy));
            ContentChanged?.Invoke();
            return busy;
        }

        PermissionDecision decision;
        if (item is QuestionItem question)
        {
            if (choice == PermissionChoice.Deny)
            {
                item.MarkAnswered("Skipped the question");
                decision = new PermissionDecision(PermissionChoice.Deny, "The user skipped the question without answering.");
            }
            else if (question.CanSubmit)
            {
                item.MarkAnswered("Answered: " + question.AnswerSummary);
                decision = new PermissionDecision(PermissionChoice.Allow, UpdatedInput: question.BuildUpdatedInput());
            }
            else
            {
                return "Nothing is chosen yet."; // Enter before anything was chosen.
            }
        }
        else
        {
            var tool = item.Request.DisplayName ?? item.Request.ToolName;
            item.MarkAnswered(item.Request.ToolName == "MoveFolder"
                ? choice == PermissionChoice.Deny ? "Stayed in the current folder" : "Approved the folder move"
                : choice switch
            {
                PermissionChoice.Allow => $"Allowed {tool}",
                PermissionChoice.AllowForSession => $"Allowed {tool} for this session",
                _ => $"Denied {tool}",
            });
            decision = new PermissionDecision(choice);
        }

        PendingPermission = Items.OfType<PermissionItem>().LastOrDefault(i => !i.IsAnswered);

        if (_backend is null)
        {
            return null;
        }

        try
        {
            await _backend.RespondAsync(item.Request, decision);
            PublishAnswered(item);
            return null;
        }
        catch (Exception ex)
        {
            var failed = "Could not send the answer: " + ex.Message;
            Items.Add(new ErrorItem(failed));
            ContentChanged?.Invoke();
            return failed;
        }
    }
}
