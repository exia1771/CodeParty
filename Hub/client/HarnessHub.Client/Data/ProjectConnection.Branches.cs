using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Conversation branches for the open conversation (branch-sessions.md §11): the timeline, thread, work panel,
/// background tasks, task history and composer follow the branch this connection shows. The main window's connection
/// can show any branch (viewing is local and never moves a harness); a branch window's connection is pinned to one.
/// A change of the shown branch rebuilds the first screen from it, starting at its newest message; reads that raced
/// the change are dropped by branch id. The direct chat's model pill lives here too because it follows the same live state.
/// </summary>
public sealed partial class ProjectConnection
{
    private ConversationBranchesViewModel branches = null!;
    private RouteModelPickerViewModel? modelPicker;
    private MemberRouteModelReader? memberRouteModels;
    private readonly Dictionary<Guid, (Guid? Connector, RouteModelPickerViewModel Picker)> memberModelPickers = [];
    private bool branchReloadRunning;
    private bool branchReloadAgain;
    private DateTimeOffset lastPickerRefresh;
    private Dictionary<Guid, string> steeringReceipts = [];
    private (Guid BranchId, IReadOnlyList<MemberView> Members, long ReadOrder)? branchMembersCache;
    private long memberReadOrder;
    private long lastSnapshotReadOrder;
    private bool branchMembersEndpointSupported = true;
    private Guid? branchMembersRefreshingFor;
    private bool branchMembersRefreshAgain;
    private bool clonePollRunning;

    /// <summary>The branch the timeline shows; null for a Hub without branches.</summary>
    private Guid? ShownBranchId => branches.IsSupported ? branches.ViewedBranchId : null;

    /// <summary>The branch this connection shows (null until known); the host reports it as foreground while a window shows it.</summary>
    public Guid? ShownBranch => ShownBranchId;

    /// <summary>The shown branch became known or changed (branch-sessions.md §6.1 foreground report).</summary>
    public event Action? ShownBranchChanged;

    /// <summary>"在新窗口打开" for a branch of this conversation (branch-sessions.md §11).</summary>
    public event Action<Guid>? BranchWindowRequested;

    /// <summary>A branch was deleted (a window pinned to it closes).</summary>
    public event Action<Guid>? BranchRemoved;

    private bool InShownBranch(MessageView message) => branches.IsActive(message.BranchId);

    private void InitializeBranches()
    {
        branches = new ConversationBranchesViewModel(gateway, projectId, group, group.PinnedBranchId);
        branches.ViewedBranchChanged += OnViewedBranchChanged;
        branches.SessionStateChanged += RefreshShownSessionActivity;
        branches.OpenWindowRequested += OnBranchWindowRequested;
        branches.PropertyChanged += OnBranchesChanged;
        branches.BranchDeleted += OnBranchDeleted;
        branches.HistoryCleared += OnBranchHistoryCleared;
        group.SetBranches(branches);
        memberRouteModels = new MemberRouteModelReader(gateway, projectId, dispatcher, Lifetime);
        group.MemberModelPickerProvider = GetMemberModelPicker;
        group.CloneFriendProvider = gateway.SupportsFriendClones ? CreateCloneFriendViewModel : null;
        workPoller.ShownBranch = () => ShownBranchId;
        backgroundPoller.ShownBranch = () => ShownBranchId;
        attributionLoader.ShownBranch = () => ShownBranchId;
        snapshotLoader.ShownBranch = () => ShownBranchId;
        backgroundPoller.BranchTitle = () => branches.IsSupported ? branches.ActiveTitle : Loc.T("Background.0001");
        group.Background.OpenChanged += OnBackgroundOpenChanged;
        if (group.IsDirect)
        {
            modelPicker = new RouteModelPickerViewModel(gateway, projectId, dispatcher);
            group.SetModelPicker(modelPicker);
        }
        group.NotifyRouteModelPickersChanged();
    }

    /// <summary>The flyout subtitle names the viewed branch; read the branch list the first time it opens so it never says a generic "当前会话".</summary>
    private async void OnBackgroundOpenChanged()
    {
        if (!group.Background.IsOpen || !branches.IsSupported || branches.IsListLoaded) return;
        try { await branches.EnsureListAsync(); }
        catch (Exception) { return; } // the title just stays generic; the list read reports its own failures
        backgroundPoller.RefreshTitle();
    }

    private void DisposeBranches()
    {
        group.Background.OpenChanged -= OnBackgroundOpenChanged;
        branches.ViewedBranchChanged -= OnViewedBranchChanged;
        branches.SessionStateChanged -= RefreshShownSessionActivity;
        branches.OpenWindowRequested -= OnBranchWindowRequested;
        branches.PropertyChanged -= OnBranchesChanged;
        branches.BranchDeleted -= OnBranchDeleted;
        branches.HistoryCleared -= OnBranchHistoryCleared;
        if (ReferenceEquals(group.Branches, branches)) group.SetBranches(null);
        if (modelPicker is not null && ReferenceEquals(group.ModelPicker, modelPicker)) group.SetModelPicker(null);
        modelPicker = null;
        memberRouteModels = null;
        group.MemberModelPickerProvider = null;
        group.CloneFriendProvider = null;
        branchMembersCache = null;
        foreach (var entry in memberModelPickers.Values) entry.Picker.Dispose();
        memberModelPickers.Clear();
        group.NotifyRouteModelPickersChanged();
        ShownBranchChanged = null;
        BranchWindowRequested = null;
        BranchRemoved = null;
    }

    private void OnViewedBranchChanged()
    {
        RefreshMemberRouteModels();
        modelPicker?.SetBranch(ShownBranchId);
        foreach (var entry in memberModelPickers.Values) entry.Picker.SetBranch(ShownBranchId);
        if (branchMembersCache is { } cached && cached.BranchId != ShownBranchId)
            branchMembersCache = null;
        var kept = group.Members.Where(member => !member.IsClone || (ShownBranchId is not null && member.ScopeBranchId == ShownBranchId)).ToList();
        if (kept.Count != group.Members.Count) group.Members = kept;
        group.WorkspaceSessions?.PruneToViewedBranch();
        group.RefreshMentionScope();
        group.NotifyRouteModelPickersChanged();
        group.Thinking.Reset();
        RefreshShownSessionActivity();
        ClearPendingFastFetch();
        ShownBranchChanged?.Invoke();
        ScheduleBranchReload();
    }

    private void RefreshShownSessionActivity()
    {
        if (Lifetime.IsCancellationRequested) return;
        var scoped = branches.ActivityMembers;
        using var memberUpdate = group.BeginMemberUpdate();
        foreach (var member in scoped)
        {
            if (!members.TryGetValue(member.AgentId, out var model)) continue;
            model.UpdateReceiver(ContractMapping.ToReceiver(member));
            model.UpdateHistoricalRuntime(member.HistoricalRuntime);
        }
        UpdateModelSessionStates();
        ApplyShownSessionActivity(scoped);
    }

    private void UpdateModelSessionStates()
    {
        if (modelPicker is not null) UpdateModelSessionState(modelPicker);
        foreach (var entry in memberModelPickers.Values) UpdateModelSessionState(entry.Picker);
    }

    private void UpdateModelSessionState(RouteModelPickerViewModel picker) =>
        picker.SetBranchSessionStatus(branches.ModelSessionStatus(picker.BranchId, picker.MembershipId));

    private async Task RefreshTurnControlsAsync()
    {
        await RefreshGatedAsync(messages: false, runtime: true);
        await branches.RefreshSessionsAsync();
    }

    private void ApplyShownSessionActivity(IReadOnlyList<MemberView> scoped)
    {
        var moved = false;
        foreach (var member in scoped)
        {
            if (member.Receiver is { Status: ReceiverStatuses.Live, ActiveTurn: { } active, SteeredInput: { } input })
                moved |= group.DefaultTurnAnchorResolver.ObserveSteering(ShownBranchId, member.MembershipId, active, input);
        }
        steeringReceipts = scoped.Where(member => member.Receiver is { Status: ReceiverStatuses.Live, SteeredInput: not null })
            .GroupBy(member => member.Receiver!.SteeredInput!.MessageId)
            .ToDictionary(receipt => receipt.Key, receipt => Loc.T("Branch.0001") + string.Join("、", receipt.Select(member => member.Name)));
        if (steeringReceipts.Count > 0)
            foreach (var message in group.Items.OfType<MessageItemViewModel>().Concat(
                group.InlineThreads.SelectMany(thread => thread.Replies.OfType<MessageItemViewModel>())))
                ApplySteeringReceipt(message);
        group.Thinking.Update(group.Members);
        var shown = ShownBranchId;
        var targets = shown is null ? lastSnapshot?.ActiveReceiverTurns ?? []
            : scoped.Where(member => member.Receiver is { ActiveTurn: not null, ReceiverInstanceId: not null }
                    && member.ParticipationConnectorId is not null)
                .Select(member =>
                {
                    var receiver = member.Receiver!;
                    return new ReceiverTurnTargetView
                    {
                        ProjectId = projectId, ProjectName = group.Name, AgentId = member.AgentId, AgentName = member.Name,
                        MembershipId = member.MembershipId, ConnectorId = member.ParticipationConnectorId!.Value,
                        ReceiverInstanceId = receiver.ReceiverInstanceId!.Value, Generation = member.Workspace?.Generation ?? 0,
                        ActiveTurn = receiver.ActiveTurn!, TurnStop = receiver.TurnStop,
                        CanStop = receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.TurnControls)?.State
                            == ReceiverCapabilityStates.Supported
                    };
                }).ToArray();
        turnControls.ApplySnapshot(targets, scoped, shown, branches.NonBaseMemberships);
        if (moved) group.RefreshChatStream();
        group.RefreshMemberSummary();
        ShowOverview();
        attributionLoader.RequestRefresh();
        snapshotLoader.RequestRuntimeRefresh();
    }

    private void ApplySteeringReceipt(MessageItemViewModel message)
    {
        if (message.MessageId is { } id && steeringReceipts.TryGetValue(id, out var status))
            message.SteeringStatus = status;
    }

    private void OnBranchWindowRequested(Guid branchId) => BranchWindowRequested?.Invoke(branchId);

    /// <summary>C5: the shown branch's history was cleared — read its timeline again from the clear point.</summary>
    private void OnBranchHistoryCleared(Guid branchId)
    {
        if (branchId != ShownBranchId) return;
        group.ClearReplyCues();
        group.InvalidateMessageMarkers();
        timelineActivities.Reset();
        attributionLoader.ResetForHistoryClear(branchId);
        snapshotLoader.ResetForHistoryClear(branchId);
        group.ChatStream.ResetForHistoryClear();
        ScheduleBranchReload();
    }

    private RouteModelPickerViewModel? GetMemberModelPicker(MemberViewModel member)
    {
        if (branches.HasNoBranches) return null;
        var current = group.FindCurrentMember(member);
        if (current is null || current.MembershipId is not { } membership) return null;
        if (group.IsDirect)
        {
            if (modelPicker is { HasRoute: true } directPicker && directPicker.MembershipId == membership)
                return directPicker;
            if (!current.IsClone) return null;
        }
        if (memberModelPickers.TryGetValue(membership, out var entry) && entry.Connector != current.ParticipationConnectorId)
        {
            entry.Picker.Dispose();
            memberModelPickers.Remove(membership);
        }
        if (!memberModelPickers.TryGetValue(membership, out entry))
        {
            var picker = new RouteModelPickerViewModel(gateway, projectId, dispatcher, current.Name);
            picker.SetPaused(inBackground || suspended);
            picker.SetBranch(ShownBranchId);
            picker.SetRoute(membership);
            UpdateModelSessionState(picker);
            memberModelPickers[membership] = entry = (current.ParticipationConnectorId, picker);
        }
        return entry.Picker;
    }

    private Task<PageResult<MessageView>> ReadShownMessagesAsync(string? before, Guid? thread, CancellationToken cancellationToken)
        => ReadMessagesAsync(ShownBranchId, before, thread, cancellationToken);

    /// <summary>
    /// Reads one page for an explicit branch. The first screen starts this before the snapshot returns,
    /// so it passes the branch known then; the post-read guard discards it if another branch is shown now.
    /// </summary>
    private async Task<PageResult<MessageView>> ReadMessagesAsync(Guid? branch, string? before, Guid? thread, CancellationToken cancellationToken)
    {
        var version = activationVersion;
        var flatPage = thread is null && group.FlatMessageTimeline;
        var page = await gateway.QueryAsync((queries, token) =>
            flatPage
                ? queries.GetTimelineMessagesAsync(projectId, branch, before, token)
                : branch is { } shown
                    ? queries.GetBranchMessagesAsync(projectId, shown, before, thread, token)
                    : queries.GetMessagesAsync(projectId, before, thread, token), cancellationToken);
        if (branch != ShownBranchId || version != activationVersion) throw new OperationCanceledException(cancellationToken);
        if (thread is not null && group.UnconfirmedTimelineMessages.Count > 0)
        {
            foreach (var reply in page.Items.Where(item => item.ParentMessageId == thread && InShownBranch(item)))
                ConfirmLocalMessage(group.UnconfirmedTimelineMessages, reply);
        }
        return page;
    }

    /// <summary>The branch the current timeline was built from; a mismatch (e.g. a switch while suspended) rebuilds it.</summary>
    private Guid? timelineBranchId;

    /// <summary>Branch titles arrived or changed: bubbles naming @branch references follow (unknown ones stay generic).</summary>
    private void OnBranchesChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationBranchesViewModel.ActiveTitle)) backgroundPoller.RefreshTitle();
        // A branch window's pinned branch never "changes", so the first report of a primary branch is when ShownBranch
        // stops being null: the host must hear it to report the window's branch as foreground (§6.1).
        if (args.PropertyName == nameof(ConversationBranchesViewModel.IsSupported)) ShownBranchChanged?.Invoke();
        if (args.PropertyName != nameof(ConversationBranchesViewModel.IsListLoaded)) return;
        // A pinned question can receive its member snapshot before its recipient metadata.
        if (branches.ViewedBranch is { IsSideQuestion: true, SideQuestionRecipientAgentId: { } recipient }
            && group.Members.All(member => member.AgentId != recipient) && lastSnapshot is { } snapshot)
            ApplyRuntime(snapshot, lastSnapshotReadOrder);
        RefreshBranchReferenceText();
        backgroundPoller.RefreshTitle();
    }

    private void OnBranchDeleted(Guid branchId)
    {
        RefreshBranchReferenceText();
        BranchRemoved?.Invoke(branchId);
    }

    private void RefreshBranchReferenceText()
    {
        foreach (var message in group.Items.OfType<MessageItemViewModel>().Concat(
            group.InlineThreads.SelectMany(thread => thread.Replies.OfType<MessageItemViewModel>())))
        {
            if (message.MessageId is not null && message.ContextBranchIds.Count > 0)
                message.ContextBranchText = branches.DescribeReferences(message.ContextBranchIds);
        }
    }

    private void ApplyBranchRuntime(ProjectSnapshotView snapshot, long snapshotReadOrder)
    {
        group.SetIdleCloseMinutes(snapshot.Project.IdleCloseMinutes);
        branches.ApplyProject(snapshot.Project.ActiveBranchId, snapshot.Project.BranchRevision);
        var effectiveMembers = EffectiveBranchMembers(snapshot.Members, snapshotReadOrder);
        branches.ApplyMembers(effectiveMembers, snapshot.Members);
        foreach (var stale in memberModelPickers.Where(entry => !effectiveMembers.Any(member => !member.Archived && member.MembershipId == entry.Key && member.ParticipationConnectorId == entry.Value.Connector)).Select(entry => entry.Key).ToArray())
        {
            memberModelPickers[stale].Picker.Dispose();
            memberModelPickers.Remove(stale);
        }
        foreach (var entry in memberModelPickers.Values) entry.Picker.SetBranch(ShownBranchId);
        if (loaded && !branchReloadRunning && timelineBranchId is not null && ShownBranchId is { } shown && shown != timelineBranchId)
            ScheduleBranchReload();
        if (modelPicker is not null)
        {
            var friend = effectiveMembers.FirstOrDefault(member => !member.Archived && member.AgentId == group.DirectAgentId);
            modelPicker.SetBranch(ShownBranchId);
            modelPicker.SetRoute(friend is { MembershipId: var membership } && membership != Guid.Empty ? membership : null);
        }
        UpdateModelSessionStates();
        RefreshMemberRouteModels();
        group.NotifyRouteModelPickersChanged();
        if (gateway.SupportsFriendClones && ShownBranchId is { } currentBranch)
        {
            if (branchMembersCache?.BranchId != currentBranch)
                _ = RefreshBranchMembersAsync(currentBranch, forceRefreshRuntime: true);
            if (effectiveMembers.Any(member => !member.Archived && member.ScopeBranchId == currentBranch
                && member.CloneStartState is FriendCloneStartStates.Pending or FriendCloneStartStates.Starting))
                EnsureCloneStartupPolling(currentBranch);
        }
    }

    private ViewModels.CloneFriendViewModel? CreateCloneFriendViewModel(MemberViewModel member)
    {
        if (!gateway.SupportsFriendClones || ShownBranchId is not { } branchId) return null;
        var branchTitle = branches.ViewedBranch?.Title is { Length: > 0 } title ? title : branches.ActiveTitle;
        return new ViewModels.CloneFriendViewModel(
            gateway,
            projectId,
            group.TeamId,
            member,
            branchId,
            branches.BranchRevision,
            branchTitle,
            OnFriendClonedAsync);
    }

    private async Task OnFriendClonedAsync(HarnessHub.Contracts.Branches.FriendCloneResult result)
    {
        branchMembersCache = null;
        await RefreshBranchMembersAsync(result.ScopeBranchId, forceRefreshRuntime: true);
        _ = branches.RefreshSessionsAsync();
        if (result.StartState is FriendCloneStartStates.Pending or FriendCloneStartStates.Starting)
            EnsureCloneStartupPolling(result.ScopeBranchId);
    }

    private IReadOnlyList<MemberView> EffectiveBranchMembers(IReadOnlyList<MemberView> snapshotMembers, long snapshotReadOrder)
    {
        if (!branches.IsSupported || ShownBranchId is not { } branchId)
            return snapshotMembers.Where(MemberVisibility.IsOrdinary).ToArray();

        var scopedSnapshot = snapshotMembers
            .Where(member => branches.IsVisibleMember(member, branchId))
            .ToArray();
        if (branchMembersCache is not { } cached || cached.BranchId != branchId)
            return scopedSnapshot;

        var byAgent = new Dictionary<Guid, MemberView>();
        foreach (var item in scopedSnapshot) byAgent[item.AgentId] = item;

        var merged = new List<MemberView>(cached.Members.Count + scopedSnapshot.Length);
        var seen = new HashSet<Guid>();
        foreach (var cachedMember in cached.Members)
        {
            if (!branches.IsVisibleMember(cachedMember, branchId)) continue;
            if (byAgent.TryGetValue(cachedMember.AgentId, out var snapMember))
            {
                merged.Add(IsFresherMember(snapMember, cachedMember, snapshotReadOrder > cached.ReadOrder)
                    ? MergeMemberFields(snapMember, cachedMember)
                    : MergeMemberFields(cachedMember, snapMember));
            }
            else
            {
                merged.Add(cachedMember);
            }
            seen.Add(cachedMember.AgentId);
        }

        // A newer branch read already excludes removed clones. Reapplying an older
        // runtime snapshot must not put those identities back into the mention list.
        if (snapshotReadOrder <= cached.ReadOrder) return merged;
        foreach (var snapMember in scopedSnapshot)
        {
            if (!seen.Contains(snapMember.AgentId) && snapMember.ScopeBranchId.HasValue)
                merged.Add(snapMember);
        }
        return merged;
    }

    private static bool IsFresherMember(MemberView candidate, MemberView baseline, bool candidateReadLater)
    {
        if (candidate.Version != baseline.Version) return candidate.Version > baseline.Version;
        var candidateGeneration = candidate.Workspace?.Generation ?? -1;
        var baselineGeneration = baseline.Workspace?.Generation ?? -1;
        if (candidateGeneration != baselineGeneration) return candidateGeneration > baselineGeneration;
        var candidateReceiver = candidate.Receiver?.ReportedAt ?? DateTimeOffset.MinValue;
        var baselineReceiver = baseline.Receiver?.ReportedAt ?? DateTimeOffset.MinValue;
        if (candidateReceiver != baselineReceiver) return candidateReceiver > baselineReceiver;
        var candidateParticipation = candidate.ParticipationUpdatedAt ?? DateTimeOffset.MinValue;
        var baselineParticipation = baseline.ParticipationUpdatedAt ?? DateTimeOffset.MinValue;
        if (candidateParticipation != baselineParticipation) return candidateParticipation > baselineParticipation;

        // The same report can have a renewed, shortened or released lease, or an offline clone can
        // advance its workspace state/request without a live receiver report. Preserve the observation
        // from the later read even when an already loaded snapshot is reapplied after a branch refresh.
        return candidateReadLater &&
            candidate.MembershipId == baseline.MembershipId &&
            candidate.ParticipationConnectorId == baseline.ParticipationConnectorId &&
            ((candidate.Receiver is { ReceiverInstanceId: { } instance } && baseline.Receiver?.ReceiverInstanceId == instance)
             || candidate.Workspace != baseline.Workspace);
    }

    private static MemberView MergeMemberFields(MemberView primary, MemberView secondary) => primary with
    {
        LifetimeCost = primary.LifetimeCost ?? secondary.LifetimeCost,
        Quota = primary.Quota ?? secondary.Quota,
        ScopeBranchId = primary.ScopeBranchId ?? secondary.ScopeBranchId,
        SourceAgentId = primary.SourceAgentId ?? secondary.SourceAgentId,
        CloneStartState = primary.CloneStartState ?? secondary.CloneStartState,
        CloneStartDetail = primary.CloneStartDetail ?? secondary.CloneStartDetail
    };

    private void CacheBranchMembers(Guid branchId, IReadOnlyList<MemberView> members, long readOrder)
    {
        if (branchMembersCache is { } cached && cached.BranchId == branchId && cached.ReadOrder > readOrder)
            return;
        branchMembersCache = (branchId, members, readOrder);
    }

    private async Task<IReadOnlyList<MemberView>?> ReadBranchMembersOrNullAsync(Guid branchId, CancellationToken cancellationToken)
    {
        if (!gateway.SupportsFriendClones || !branchMembersEndpointSupported) return null;
        try
        {
            var result = await gateway.QueryAsync((queries, token) => queries.GetBranchMembersAsync(projectId, branchId, token), cancellationToken);
            return result.Members;
        }
        catch (NotSupportedException)
        {
            branchMembersEndpointSupported = false;
            return null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task RefreshBranchMembersAsync(Guid branchId, bool forceRefreshRuntime)
    {
        if (!gateway.SupportsFriendClones || !branchMembersEndpointSupported || Lifetime.IsCancellationRequested || ShownBranchId != branchId) return;
        if (branchMembersRefreshingFor == branchId)
        {
            branchMembersRefreshAgain = true;
            return;
        }

        branchMembersRefreshingFor = branchId;
        try
        {
            do
            {
                branchMembersRefreshAgain = false;
                var readOrder = ++memberReadOrder;
                var loadedMembers = await ReadBranchMembersOrNullAsync(branchId, Lifetime);
                if (Lifetime.IsCancellationRequested || ShownBranchId != branchId || loadedMembers is null) return;
                CacheBranchMembers(branchId, loadedMembers, readOrder);
                if (forceRefreshRuntime && lastSnapshot is { } snapshot && !branchReloadRunning && !suspended)
                {
                    ApplyRuntime(snapshot, lastSnapshotReadOrder);
                    _ = branches.RefreshSessionsAsync();
                }
            }
            while (branchMembersRefreshAgain && ShownBranchId == branchId && !Lifetime.IsCancellationRequested);
        }
        finally
        {
            if (branchMembersRefreshingFor == branchId) branchMembersRefreshingFor = null;
        }
    }

    private void EnsureCloneStartupPolling(Guid branchId)
    {
        if (clonePollRunning || Lifetime.IsCancellationRequested) return;
        clonePollRunning = true;
        _ = PollCloneStartupAsync(branchId);
    }

    private async Task PollCloneStartupAsync(Guid branchId)
    {
        try
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(1200, Lifetime);
                if (Lifetime.IsCancellationRequested || ShownBranchId != branchId) return;
                if (inBackground || suspended) continue;
                branchMembersCache = null;
                await RefreshBranchMembersAsync(branchId, forceRefreshRuntime: true);
                var stillStarting = branches.ActivityMembers.Any(member => !member.Archived
                    && member.ScopeBranchId == branchId
                    && member.CloneStartState is FriendCloneStartStates.Pending or FriendCloneStartStates.Starting);
                if (!stillStarting) return;
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            clonePollRunning = false;
        }
    }

    /// <summary>
    /// Receiver events (catalog, receipts, online state) re-read the model pill, at most every two seconds.
    /// The member hover cards only re-read their route configuration when the model configuration, catalog or
    /// connector actually changed; an ordinary runtime report never forces a group-wide read.
    /// </summary>
    private void RefreshModelPickerSoon(bool modelConfigChanged)
    {
        if (inBackground || suspended) return;
        var now = DateTimeOffset.UtcNow;
        if (now - lastPickerRefresh < TimeSpan.FromSeconds(2)) return;
        lastPickerRefresh = now;
        if (modelPicker is not null) _ = modelPicker.RefreshAsync();
        foreach (var entry in memberModelPickers.Values) _ = entry.Picker.RefreshAsync();
        RefreshMemberRouteModels(force: modelConfigChanged);
    }

    /// <summary>
    /// Member hover cards show this route's configured model / reasoning effort while the receiver reported no
    /// runtime yet (a new session before its first message). Read-only; the composer picker owns saving.
    /// </summary>
    private void RefreshMemberRouteModels(bool force = false) =>
        memberRouteModels?.Refresh(group.Members, ShownBranchId, force);

    /// <summary>Called on the UI thread whenever the shown branch moved; coalesces bursts into one rebuild at a time.</summary>
    private void ScheduleBranchReload()
    {
        if (Lifetime.IsCancellationRequested) return;
        activationVersion++;
        ResetActivationToken();
        branchReloadAgain = true;
        ReleaseTimelineBuildSends();
        // Invalidate and mask synchronously, before waiting on a history read or the initial build.
        // Failed sends are recovered before clearing; pending sends retain their own completion callback.
        foreach (var failed in group.Items.OfType<MessageItemViewModel>()
            .Where(message => message.IsMine && message.MessageId is null && message.IsFailed).ToArray())
            group.RestoreDetachedSend(failed);
        group.Thread = null;
        group.ReplyTarget = null;
        group.BeginHistoryLoad(historyLoadOwner);
        historicalAuthors.Clear();
        timelineReferences.Clear();
        group.ResetTimeline(ShownBranchId);
        group.ClearReplyCues();
        group.InvalidateMessageMarkers();
        group.ReconcileBranchReferences();
        if (loaded && !suspended) BeginTimelineRebuildStaging(BranchBucketKey(ShownBranchId));
        workPoller.Restart();
        backgroundPoller.Restart();
        failurePoller.Restart();
        timelineActivities.Reset();
        attributionLoader.Restart();
        snapshotLoader.Restart();
        if (!loaded || suspended || branchReloadRunning) return;
        _ = ReloadForBranchAsync();
    }

    /// <summary>Serializes branch timeline rebuilds with history reads; runtime snapshot and branch members hydrate asynchronously after history is shown.</summary>
    private async Task ReloadForBranchAsync()
    {
        if (branchReloadRunning) return;
        branchReloadRunning = true;
        branchReloadIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            do
            {
                branchReloadAgain = false;
                if (suspended || Lifetime.IsCancellationRequested) { branchReloadAgain = true; return; }
                var version = activationVersion;
                var branchToken = ActivationToken;
                var retryAfterError = false;
                (int Version, Guid? TargetBranchId, long BranchReadOrder,
                    Task<(ProjectSnapshotView Snapshot, long ReadOrder)> SnapshotTask,
                    Task<IReadOnlyList<MemberView>?> BranchMembersTask,
                    CancellationToken BranchToken)? runtimeHydration = null;

                var historyAcquired = false;
                try
                {
                    await historyGate.WaitAsync(branchToken);
                    historyAcquired = true;
                    if (suspended || Lifetime.IsCancellationRequested) { branchReloadAgain = true; return; }
                    if (version != activationVersion || branchToken.IsCancellationRequested) { branchReloadAgain = true; continue; }

                    var targetBranchId = ShownBranchId;
                    var targetBranchKey = BranchBucketKey(targetBranchId);
                    BeginTimelineRebuildStaging(targetBranchKey);
                    var branchReadOrder = ++memberReadOrder;
                    var branchMembersTask = gateway.SupportsFriendClones && targetBranchId is { } bid
                        ? ReadBranchMembersOrNullAsync(bid, branchToken)
                        : Task.FromResult<IReadOnlyList<MemberView>?>(null);
                    var snapshotTask = ReadRuntimeSnapshotAsync(branchToken);
                    var pageTask = ReadShownMessagesAsync(null, null, branchToken);
                    PageResult<MessageView> page;
                    try
                    {
                        // Await the timeline page before runtime snapshot so slow snapshot/runtime never blocks fast-path switch rendering.
                        page = await pageTask;
                    }
                    catch
                    {
                        ObserveFaulted(snapshotTask);
                        ObserveFaulted(branchMembersTask);
                        throw;
                    }
                    if (suspended || Lifetime.IsCancellationRequested)
                    {
                        ObserveFaulted(snapshotTask);
                        ObserveFaulted(branchMembersTask);
                        branchReloadAgain = true;
                        return;
                    }
                    if (version != activationVersion || branchToken.IsCancellationRequested)
                    {
                        ObserveFaulted(snapshotTask);
                        ObserveFaulted(branchMembersTask);
                        branchReloadAgain = true;
                        continue;
                    }
                    replyTallies.Clear();
                    if (!await BuildTimelineAsync(lastSnapshot?.Tasks ?? [], page, keepUnsent: false, expectedVersion: version))
                    {
                        ObserveFaulted(snapshotTask);
                        ObserveFaulted(branchMembersTask);
                        branchReloadAgain = true;
                        continue;
                    }
                    var exactCursor = page.EventCursor;
                    if (exactCursor is { } exact)
                    {
                        branchPageCursors[targetBranchKey] = Math.Max(branchPageCursors.GetValueOrDefault(targetBranchKey), exact);
                        shownRootSeq = Math.Max(shownRootSeq, exact);
                        if (unappliedByBranch.TryGetValue(targetBranchKey, out var targetBucket))
                        {
                            foreach (var seq in targetBucket.Keys.Where(seq => seq <= exact).ToList())
                                targetBucket.Remove(seq);
                        }
                    }
                    var replayed = CompleteTimelineRebuildStaging(targetBranchKey, exactCursor);
                    if (replayed.Count > 0) await ProcessEventsAsync(replayed);
                    group.EndHistoryLoad(historyLoadOwner);
                    runtimeHydration = (version, targetBranchId, branchReadOrder, snapshotTask, branchMembersTask, branchToken);
                }
                catch (OperationCanceledException) when (!Lifetime.IsCancellationRequested)
                {
                    branchReloadAgain = !suspended;
                }
                catch (Exception exception) when (!Lifetime.IsCancellationRequested)
                {
                    // Never reveal the previous branch after a failed reload.
                    reportStatus(UiError.From(exception));
                    branchReloadAgain = true;
                    retryAfterError = true;
                }
                finally
                {
                    if (historyAcquired) historyGate.Release();
                }

                if (runtimeHydration is { } hydration)
                {
                    _ = ApplyBranchRuntimeAfterReloadAsync(
                        hydration.Version,
                        hydration.TargetBranchId,
                        hydration.BranchReadOrder,
                        hydration.SnapshotTask,
                        hydration.BranchMembersTask,
                        hydration.BranchToken);
                }
                else if (retryAfterError && !branchToken.IsCancellationRequested)
                {
                    try { await Task.Delay(RetryDelay, branchToken); }
                    catch (OperationCanceledException) when (!Lifetime.IsCancellationRequested) { }
                }
            }
            while (branchReloadAgain && !Lifetime.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        finally
        {
            branchReloadRunning = false;
            if (!branchReloadAgain || Lifetime.IsCancellationRequested || suspended)
            {
                AbortTimelineRebuildStaging();
                group.EndHistoryLoad(historyLoadOwner);
            }
            branchReloadIdle.TrySetResult();
        }
    }

    private async Task ApplyBranchRuntimeAfterReloadAsync(
        int version,
        Guid? targetBranchId,
        long branchReadOrder,
        Task<(ProjectSnapshotView Snapshot, long ReadOrder)> snapshotTask,
        Task<IReadOnlyList<MemberView>?> branchMembersTask,
        CancellationToken branchToken)
    {
        var acquired = false;
        try
        {
            var (snapshot, snapshotReadOrder) = await snapshotTask;
            var fetchedBranchMembers = await branchMembersTask;
            if (suspended || Lifetime.IsCancellationRequested || branchToken.IsCancellationRequested || version != activationVersion)
                return;
            await refreshGate.WaitAsync(branchToken);
            acquired = true;
            if (suspended || Lifetime.IsCancellationRequested || branchToken.IsCancellationRequested || version != activationVersion)
                return;
            var branchMembersApplied = false;
            if (fetchedBranchMembers is not null && targetBranchId is { } resolvedBranch && resolvedBranch == ShownBranchId)
            {
                CacheBranchMembers(resolvedBranch, fetchedBranchMembers, branchReadOrder);
                branchMembersApplied = branchMembersCache is { } cached
                    && cached.BranchId == resolvedBranch
                    && cached.ReadOrder == branchReadOrder;
            }
            if (snapshotReadOrder >= lastSnapshotReadOrder)
            {
                ApplyRuntime(snapshot, snapshotReadOrder);
                reportStatus(null);
            }
            else if (branchMembersApplied && lastSnapshot is { } newerSnapshot)
            {
                // Preserve the newer snapshot already applied on this branch while surfacing newly cached branch members.
                ApplyRuntime(newerSnapshot, lastSnapshotReadOrder);
            }
        }
        catch (OperationCanceledException)
        {
            ObserveFaulted(snapshotTask);
            ObserveFaulted(branchMembersTask);
        }
        catch (Exception exception) when (!Lifetime.IsCancellationRequested)
        {
            ObserveFaulted(snapshotTask);
            ObserveFaulted(branchMembersTask);
            if (!branchToken.IsCancellationRequested && version == activationVersion && !suspended)
                reportStatus(UiError.From(exception));
        }
        finally
        {
            if (acquired) refreshGate.Release();
        }
    }

    /// <summary>Completed whenever no branch rebuild is running (navigation waits for it after a browse).</summary>
    private TaskCompletionSource branchReloadIdle = CompletedIdle();

    private static TaskCompletionSource CompletedIdle()
    {
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        idle.TrySetResult();
        return idle;
    }

    /// <summary>
    /// A search hit in another branch browses there first (groups, local browsing) and then navigates: wait until the
    /// timeline has been rebuilt from the newly viewed branch, so the target is looked up in the right history.
    /// </summary>
    private async Task WaitForBranchReloadAsync(CancellationToken cancellationToken)
    {
        while (branchReloadRunning) await branchReloadIdle.Task.WaitAsync(cancellationToken);
    }
}
