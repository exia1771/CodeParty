using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Local;

namespace HarnessHub.Client.ViewModels;

/// <summary>
/// Branch windows and the foreground report (branch-sessions.md §6.1 / §11). A branch window shows one branch of a
/// conversation for its whole life through its own <see cref="GroupViewModel"/> and live connection, so its chat,
/// 全景, 后台任务 and task history follow that branch while the main window looks at any other. Whenever a window
/// shows, hides or changes branch, the set of branches visible on screen is reported per conversation; the service
/// treats every other open session as background and closes it after the group's idle threshold.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly Dictionary<(Guid Project, Guid Branch), GroupViewModel> branchViews = [];
    private readonly Dictionary<(Guid Project, Guid Branch), string> branchDrafts = [];
    private readonly HashSet<(Guid Project, Guid Branch)> forgottenBranchDrafts = [];
    private readonly List<ChatWindowViewModel> popOutWindows = [];
    private readonly Dictionary<Guid, HashSet<Guid>> reportedForeground = [];
    private bool foregroundScheduled;
    private bool foregroundRunning;
    private bool foregroundAgain;
    private UiStateStore.Snapshot? startupWindows;
    private List<UiStateStore.ChatWindowState>? closingPopOuts;
    private long chatWindowRevision;

    internal void NoteMainChatOpened()
    {
        chatWindowRevision++;
        closingPopOuts = null;
    }

    internal void NotePopOutOpened(GroupViewModel group)
    {
        chatWindowRevision++;
        // Replay in activation order so the last active conversation opens last.
        var index = popOutWindows.FindIndex(window => ReferenceEquals(window.SelectedGroup, group));
        if (index < 0 || index == popOutWindows.Count - 1) return;
        var active = popOutWindows[index];
        popOutWindows.RemoveAt(index);
        popOutWindows.Add(active);
    }

    private List<UiStateStore.ChatWindowState> CapturePopOuts()
    {
        var windows = new List<UiStateStore.ChatWindowState>();
        if (!Settings.RestorePopOuts) return windows;
        foreach (var window in popOutWindows)
        {
            var group = window.SelectedGroup;
            if (group.ProjectId is not { } project || !serviceGroups.Contains(group.BranchViewSource ?? group)) continue;
            windows.Add(new UiStateStore.ChatWindowState(project,
                group.PinnedBranchId ?? group.Branches?.ViewedBranchId ?? group.PreferredBranchId,
                group.IsBranchView ? UiStateStore.ChatWindowKind.Branch : UiStateStore.ChatWindowKind.PopOut));
        }
        return windows;
    }

    // RequestClose closes the related windows before the host decides whether to exit or hide to tray.
    internal void CaptureClosingPopOuts() => closingPopOuts = CapturePopOuts();

    internal void SaveChatWindows()
    {
        chatWindowRevision++;
        if (UiState is not { } store || isShuttingDown) return;
        var main = SelectedGroup is { ProjectId: { } mainProject } selected
            ? new UiStateStore.ChatWindowState(mainProject, selected.Branches?.ViewedBranchId ?? selected.PreferredBranchId, UiStateStore.ChatWindowKind.Main)
            : null;
        store.SetChatWindows(main, closingPopOuts ?? CapturePopOuts());
    }

    internal Task ReopenPopOutsAsync()
    {
        var saved = closingPopOuts;
        closingPopOuts = null;
        return saved is null ? Task.CompletedTask : RestorePopOutsAsync(saved, gateway.Generation);
    }

    private async Task RestorePopOutsAsync(IReadOnlyList<UiStateStore.ChatWindowState> windows, long generation)
    {
        var availableBranches = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var saved in windows)
        {
            if (!Settings.RestorePopOuts || isShuttingDown || generation != gateway.Generation) return;
            var group = serviceGroups.FirstOrDefault(item => item.ProjectId == saved.ProjectId);
            if (group is null) continue;
            if (saved.Kind == UiStateStore.ChatWindowKind.PopOut)
            {
                if (saved.BranchId is { } preferred) group.PreferredBranchId = preferred;
                PopOutRequested?.Invoke(group);
                continue;
            }
            if (saved.BranchId is not { } branchId) continue;
            if (!availableBranches.TryGetValue(saved.ProjectId, out var ids))
            {
                var revision = chatWindowRevision;
                try
                {
                    var branches = await gateway.QueryAsync((queries, token) => queries.GetConversationBranchesAsync(saved.ProjectId, token), CancellationToken.None);
                    ids = branches.Branches.Where(row => row.ProjectId == saved.ProjectId).Select(row => row.BranchId).ToHashSet();
                }
                catch (Exception)
                {
                    // A failed branch lookup must not prevent restoring other conversations.
                    ids = [];
                }
                if (!Settings.RestorePopOuts || isShuttingDown || generation != gateway.Generation || revision != chatWindowRevision) return;
                availableBranches[saved.ProjectId] = ids;
            }
            if (ids.Contains(branchId) && serviceGroups.Contains(group)) OpenBranchWindow(group, branchId);
        }
    }

    /// <summary>"在新窗口打开" a branch: opens (or brings forward) the window bound to (conversation, branch).</summary>
    public void OpenBranchWindow(GroupViewModel source, Guid branchId)
    {
        if (isShuttingDown) return;
        var questionSource = source.Branches?.Branches.FirstOrDefault(item => item.BranchId == branchId)?.SideQuestionSourceBranchId;
        source = source.BranchViewSource ?? source;
        if (source.ProjectId is not { } projectId) return;
        if (!branchViews.TryGetValue((projectId, branchId), out var view))
        {
            view = CreateBranchView(source, projectId, branchId);
            view.OpeningQuestionSource = questionSource;
            branchViews[(projectId, branchId)] = view;
        }
        PopOutRequested?.Invoke(view);
    }

    private GroupViewModel CreateBranchView(GroupViewModel source, Guid projectId, Guid branchId)
    {
        var view = new GroupViewModel(source.Name, source.Topic, source.Palette, [], new ProjectMessageChannel(gateway, projectId, () => branchId))
        {
            ProjectId = projectId,
            TeamId = source.TeamId,
            IsDirect = source.IsDirect,
            IsTaskConversation = source.IsTaskConversation,
            DirectAgentId = source.DirectAgentId,
            Avatars = source.Avatars,
            OpenMember = member => DetailMember = member,
            PinnedBranchId = branchId,
            BranchViewSource = source
        };
        if (branchDrafts.TryGetValue((projectId, branchId), out var savedDraft)) view.Draft = savedDraft;
        view.PropertyChanged += (_, changed) =>
        {
            if (changed.PropertyName != nameof(GroupViewModel.Draft) || forgottenBranchDrafts.Contains((projectId, branchId))) return;
            RememberBranchDraft(projectId, branchId, view.Draft);
        };
        view.ApplyDetails(source.Name, source.Repository, source.DefaultBranch, source.ProjectVersion, source.ExecutionApproval, source.ReviewPolicy,
            source.NotifyUnmentionedMembers, source.AllowHarnessAcceptanceRequests, source.AvatarRef);
        view.SetReceiversLocked(source.ReceiversLocked);
        view.SetIdleCloseMinutes(source.IdleCloseMinutes);
        view.SetServiceMessageCount(source.ServiceMessageCount);
        view.SetUserCallName(source.UserCallName);
        view.SupportsUnifiedExtensions = gateway.SupportsUnifiedExtensions;
        view.SupportsLocalExtensionMentions = gateway.SupportsLocalExtensionMentions;
        view.SupportsBuiltinExtensionMentions = gateway.SupportsBuiltinExtensionMentions;
        view.LoadAvailableExtensions = () => FetchInstalledExtensionsAsync(view);
        if (source.ExtensionsLoaded && (source.PinnedBranchId ?? source.Branches?.ViewedBranchId) == branchId) view.SetAvailableExtensions(source.AvailableExtensions);
        // A branch window shares the conversation's service generation; read the same handshake value.
        view.Composer.ApplyLimit(gateway.AttachmentsPerMessageLimit);
        view.UserMentioned += message => UserMentioned?.Invoke(view, message);
        view.BranchReadChanged += (readBranch, seq) =>
        {
            if (readBranch == branchId && HasVisiblePopOut(view) && live.TryGetValue(view, out var entry) && entry.Connection.IsLoaded)
                source.MarkBranchRead(branchId, seq);
        };
        return view;
    }

    private void RestoreBranchDrafts()
    {
        foreach (var pair in uiSnapshot.BranchDrafts) branchDrafts[pair.Key] = pair.Value;
    }

    private void RememberBranchDraft(Guid projectId, Guid branchId, string? text)
    {
        var key = (projectId, branchId);
        if (string.IsNullOrWhiteSpace(text)) branchDrafts.Remove(key);
        else branchDrafts[key] = text;
        if (UiState is { } store) store.SetBranchDraft(projectId, branchId, text);
    }

    private void FlushBranchDraft(GroupViewModel view)
    {
        if (view is not { IsBranchView: true, ProjectId: { } projectId, PinnedBranchId: { } branchId }) return;
        if (forgottenBranchDrafts.Contains((projectId, branchId))) return;
        var text = view.Draft;
        if (string.IsNullOrWhiteSpace(text)) branchDrafts.Remove((projectId, branchId));
        else branchDrafts[(projectId, branchId)] = text;
        if (UiState is { } store) store.FlushBranchDraft(projectId, branchId, text);
    }

    /// <summary>A live connection of this conversation saw a branch deleted: a window pinned to it closes.</summary>
    private void OnBranchRemoved(Guid? projectId, Guid branchId)
    {
        if (projectId is { } project)
        {
            forgottenBranchDrafts.Add((project, branchId));
            branchDrafts.Remove((project, branchId));
            UiState?.ForgetBranchDraft(project, branchId);
        }
        closingPopOuts?.RemoveAll(window => window.ProjectId == projectId && window.Kind == UiStateStore.ChatWindowKind.Branch && window.BranchId == branchId);
        if (projectId is { } projectForView && branchViews.TryGetValue((projectForView, branchId), out var view)) ConversationRemoved?.Invoke(view);
    }

    /// <summary>The conversation left the list (deleted, archived): its branch windows close with it.</summary>
    private void CloseBranchViews(GroupViewModel source)
    {
        closingPopOuts?.RemoveAll(window => window.ProjectId == source.ProjectId);
        foreach (var view in branchViews.Values.Where(view => ReferenceEquals(view.BranchViewSource, source)).ToList())
            ConversationRemoved?.Invoke(view);
    }

    /// <summary>Wires a new live connection to the window host: foreground report, "新窗口", deleted branches.</summary>
    private void Observe(ProjectConnection created, GroupViewModel group)
    {
        if (group.Branches is { } branches) branches.SharesReadStateAcrossWindows = true;
        created.ShownBranchChanged += ScheduleForegroundReport;
        created.BranchWindowRequested += branchId => OpenBranchWindow(group, branchId);
        created.BranchRemoved += branchId => OnBranchRemoved(group.ProjectId, branchId);
    }

    private void TrackPopOut(ChatWindowViewModel window)
    {
        popOutWindows.Add(window);
        ScheduleForegroundReport();
    }

    private bool HasVisiblePopOut(GroupViewModel group) =>
        popOutWindows.Any(window => ReferenceEquals(window.SelectedGroup, group) && window.IsOnScreen);

    internal void PopOutVisibilityChanged(ChatWindowViewModel window)
    {
        var group = window.SelectedGroup;
        if (live.TryGetValue(group, out var entry))
        {
            entry.Connection.SetBackground(IsBackgroundFor(group, entry));
            MarkVisiblePopOutRead(window, entry.Connection);
        }
        ScheduleForegroundReport();
    }

    private static void MarkVisiblePopOutRead(ChatWindowViewModel window, ProjectConnection connection)
    {
        if (!window.IsOnScreen || connection.SeenCursor is not { } seq) return;
        var group = window.SelectedGroup;
        var source = group.BranchViewSource ?? group;
        if (connection.ShownBranch is { } branch) source.MarkBranchRead(branch, seq);
        else if (!group.IsBranchView) source.MarkUnbranchedRead(seq);
    }

    private void UntrackPopOut(ChatWindowViewModel window)
    {
        popOutWindows.Remove(window);
        if (window.SelectedGroup is { IsBranchView: true, ProjectId: { } project, PinnedBranchId: { } branch }
            && branchViews.TryGetValue((project, branch), out var view) && ReferenceEquals(view, window.SelectedGroup))
        {
            FlushBranchDraft(view);
            branchViews.Remove((project, branch));
        }
        ScheduleForegroundReport();
    }

    /// <summary>Coalesces bursts (a window opening and its first snapshot) into one report pass on the UI thread.</summary>
    internal void ScheduleForegroundReport()
    {
        if (isShuttingDown || dispatcher is null || foregroundScheduled) return;
        foregroundScheduled = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            foregroundScheduled = false;
            _ = ReportForegroundAsync();
        });
    }

    /// <summary>Which branches each conversation shows on screen right now: the main window (when not minimized / in the tray) and every visible pop-out.</summary>
    private Dictionary<Guid, HashSet<Guid>> VisibleBranches()
    {
        var visible = new Dictionary<Guid, HashSet<Guid>>();
        void Add(GroupViewModel? group)
        {
            if (group?.ProjectId is not { } project || !live.TryGetValue(group, out var entry) || entry.Connection.ShownBranch is not { } branch) return;
            if (!visible.TryGetValue(project, out var set)) visible[project] = set = [];
            set.Add(branch);
        }

        if (!isInBackground && IsChatSection) Add(connectedGroup);
        foreach (var window in popOutWindows.Where(window => window.IsOnScreen)) Add(window.SelectedGroup);
        return visible;
    }

    private async Task ReportForegroundAsync()
    {
        if (foregroundRunning) { foregroundAgain = true; return; }
        foregroundRunning = true;
        try
        {
            do
            {
                foregroundAgain = false;
                var visible = VisibleBranches();
                foreach (var project in visible.Keys.Union(reportedForeground.Keys).ToList())
                {
                    if (isShuttingDown) return;
                    var next = visible.GetValueOrDefault(project) ?? [];
                    if (reportedForeground.TryGetValue(project, out var last) && last.SetEquals(next)) continue;
                    if (next.Count == 0) reportedForeground.Remove(project);
                    else reportedForeground[project] = next;
                    try
                    {
                        var branchIds = next.ToArray();
                        await gateway.AdminAsync(async admin => { await admin.SetForegroundBranchesAsync(project, branchIds); return true; });
                    }
                    catch (Exception)
                    {
                        // Archived or gone: nothing to keep in the foreground. Anything else is retried on the next change,
                        // and the service treats an unreported branch as background, which only shortens its idle time.
                        reportedForeground.Remove(project);
                    }
                }
            }
            while (foregroundAgain && !isShuttingDown);
        }
        finally
        {
            foregroundRunning = false;
        }
    }
}
