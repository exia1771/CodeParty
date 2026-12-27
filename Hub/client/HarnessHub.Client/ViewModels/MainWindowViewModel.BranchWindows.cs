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
    private GroupViewModel? lastOpenedPopOut;
    private Guid? lastPopOutBranch;
    private long chatWindowRevision;

    internal void NoteMainChatOpened()
    {
        chatWindowRevision++;
        // Changing the main selection does not close an independent window.
        if (lastOpenedPopOut is null || popOutWindows.Any(window => ReferenceEquals(window.SelectedGroup, lastOpenedPopOut))) return;
        lastOpenedPopOut = null;
        lastPopOutBranch = null;
    }

    internal void NotePopOutOpened(GroupViewModel group)
    {
        chatWindowRevision++;
        lastOpenedPopOut = group;
        lastPopOutBranch = group.PinnedBranchId ?? group.Branches?.ViewedBranchId ?? group.PreferredBranchId;
    }

    internal void NotePopOutClosed(GroupViewModel group)
    {
        if (ReferenceEquals(lastOpenedPopOut, group))
        {
            lastOpenedPopOut = popOutWindows.LastOrDefault()?.SelectedGroup;
            lastPopOutBranch = null;
        }
        SaveLastChatWindow();
    }

    internal void SaveLastChatWindow()
    {
        chatWindowRevision++;
        if (UiState is not { } store || isShuttingDown) return;
        var popOut = lastOpenedPopOut is { } window && serviceGroups.Contains(window.BranchViewSource ?? window) ? window : null;
        var main = SelectedGroup is { ProjectId: { } mainProject } selected
            ? new UiStateStore.ChatWindowState(mainProject, selected.Branches?.ViewedBranchId ?? selected.PreferredBranchId, UiStateStore.ChatWindowKind.Main)
            : null;
        if (popOut?.ProjectId is not { } project)
        {
            if (main is not null) store.SetLastWindow(main);
            return;
        }
        var kind = popOut.IsBranchView ? UiStateStore.ChatWindowKind.Branch : UiStateStore.ChatWindowKind.PopOut;
        lastPopOutBranch = popOut.PinnedBranchId ?? popOut.Branches?.ViewedBranchId ?? popOut.PreferredBranchId ?? lastPopOutBranch;
        store.SetLastWindow(new UiStateStore.ChatWindowState(project, lastPopOutBranch, kind), main);
    }

    internal Task ReopenLastPopOutAsync()
    {
        if (lastOpenedPopOut is not { ProjectId: { } project } window) return Task.CompletedTask;
        var source = window.BranchViewSource ?? window;
        if (!serviceGroups.Contains(source)) return Task.CompletedTask;
        var kind = window.IsBranchView ? UiStateStore.ChatWindowKind.Branch : UiStateStore.ChatWindowKind.PopOut;
        return RestorePopOutAsync(new UiStateStore.ChatWindowState(project, window.PinnedBranchId ?? lastPopOutBranch, kind), source, gateway.Generation);
    }

    private async Task RestorePopOutAsync(UiStateStore.ChatWindowState saved, GroupViewModel group, long generation)
    {
        if (isShuttingDown) return;
        if (saved.Kind == UiStateStore.ChatWindowKind.PopOut)
        {
            if (saved.BranchId is { } preferred) group.PreferredBranchId = preferred;
            PopOutRequested?.Invoke(group);
            return;
        }
        if (saved.Kind != UiStateStore.ChatWindowKind.Branch || saved.BranchId is not { } branchId) return;

        var revision = chatWindowRevision;
        try
        {
            var branches = await gateway.QueryAsync((queries, token) => queries.GetConversationBranchesAsync(saved.ProjectId, token), CancellationToken.None);
            if (!isShuttingDown && generation == gateway.Generation && revision == chatWindowRevision && serviceGroups.Contains(group) &&
                branches.Branches.Any(branch => branch.BranchId == branchId && branch.ProjectId == saved.ProjectId))
            {
                OpenBranchWindow(group, branchId);
            }
        }
        catch (Exception)
        {
            // Keep the main selection intact if the branch window cannot be reopened.
        }
    }

    /// <summary>"在新窗口打开" a branch: opens (or brings forward) the window bound to (conversation, branch).</summary>
    public void OpenBranchWindow(GroupViewModel source, Guid branchId)
    {
        if (isShuttingDown) return;
        source = source.BranchViewSource ?? source;
        if (source.ProjectId is not { } projectId) return;
        if (!branchViews.TryGetValue((projectId, branchId), out var view))
        {
            view = CreateBranchView(source, projectId, branchId);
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
        if (lastOpenedPopOut is { } last && last.ProjectId == projectId && last.PinnedBranchId == branchId)
        {
            chatWindowRevision++;
            lastOpenedPopOut = null;
            lastPopOutBranch = null;
        }
        if (projectId is { } projectForView && branchViews.TryGetValue((projectForView, branchId), out var view)) ConversationRemoved?.Invoke(view);
    }

    /// <summary>The conversation left the list (deleted, archived): its branch windows close with it.</summary>
    private void CloseBranchViews(GroupViewModel source)
    {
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
