using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

/// <summary>Controls explicit native executions. A pending request never claims that execution stopped.</summary>
public sealed class ReceiverTurnControlsViewModel : ObservableObject, IDisposable
{
    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer freshness = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset nextExpiry = DateTimeOffset.MaxValue;
    private readonly Dictionary<Guid, StopObservation> observations = [];
    private readonly Dictionary<Guid, string> resumeKeys = [];
    private readonly Dictionary<Guid, long> resumeCursors = [];
    private readonly Dictionary<(Guid Project, Guid Membership, Guid Connector, Guid Instance, long Generation, Guid Execution, string Action),
        (string Key, RequestReceiverTurnStopCommand Command)> attempts = [];
    private ReceiverTurnTargetItem? selectedTarget;
    private bool isBusy;
    private bool polling;
    private bool paused;
    private string? error;
    private Guid? errorTargetMembershipId;
    private string? unsupportedMessage;
    private IReadOnlyList<MemberView> ownMembers = [];
    private Guid? branchScope;
    private int branchScopeVersion;
    private IReadOnlySet<Guid> nonBaseMemberships = new HashSet<Guid>();
    private sealed record StopObservation(Guid ProjectId, string Label, ReceiverTurnStopView View, string? Notice = null);

    public ReceiverTurnControlsViewModel(ServiceGateway gateway, Guid projectId)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        StopCommand = new RelayCommand(() => _ = StopAsync(), () => CanStop);
        poll.Tick += async (_, _) => await PollAsync();
        freshness.Tick += (_, _) =>
        {
            // Fresh reports already publish synchronously. Time alone only
            // changes these rows when a receiver lease expires.
            if (DateTimeOffset.UtcNow < nextExpiry && !observations.Values.Any(item => item.View.State == "requested")) return;
            foreach (var item in observations.Values.Where(item => item.ProjectId == projectId && item.View.State == "requested").ToArray())
                ObserveMember(item, ownMembers.FirstOrDefault(member => member.MembershipId == item.View.MembershipId));
            RaiseState(); UpdatePoll();
        };
        ObserveLanguage<ReceiverTurnControlsViewModel>(static self => self.RaiseState());
    }
    public ObservableCollection<ReceiverTurnTargetItem> Targets { get; } = [];
    public ObservableCollection<ReceiverTurnStatusItem> StatusRows { get; } = [];
    public ReceiverTurnTargetItem? SelectedTarget
    {
        get => selectedTarget;
        set { if (SetProperty(ref selectedTarget, value)) RaiseState(); }
    }
    public bool HasChoices => Targets.Count > 1;
    public bool HasTarget => SelectedTarget is not null;
    public bool IsVisible => HasTarget || observations.Count > 0 || UnsupportedMessage is not null || Error is not null;
    private static bool IsLive(MemberView member) => !member.Archived && member.Receiver is { Status: ReceiverStatuses.Live } report && report.ExpiresAt > DateTimeOffset.UtcNow;
    private bool IsTargetLive(ReceiverTurnTargetItem target) => ownMembers.FirstOrDefault(member => member.MembershipId == target.View.MembershipId) is { } member &&
        IsLive(member) && member.ParticipationConnectorId == target.View.ConnectorId && member.Receiver?.ReceiverInstanceId == target.View.ReceiverInstanceId &&
        (member.Workspace is null || member.Workspace.Generation == target.View.Generation) && !ReceiverTurnFacts.IsConfirmedEnded(member) &&
        StopFor(target)?.State is not ("interrupted" or "already_finished");
    private bool HasOwnActivity => ownMembers.Any(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member) && member.Receiver is { } report &&
        report.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser);
    private MemberView? MemberFor(ReceiverTurnStopView stop) => ownMembers.FirstOrDefault(member => member.MembershipId == stop.MembershipId);
    private bool IsCurrentPause(ReceiverTurnStopView stop) => MemberFor(stop) is { } member && member.Receiver?.TurnStop?.RequestId == stop.RequestId && ReceiverTurnFacts.IsPauseCurrent(member, stop);
    private bool IsResumePending(ReceiverTurnStopView stop)
    {
        if (stop.ResumeMessageId is null || stop.State != "interrupted" || MemberFor(stop) is not { } member || !SameRoute(member, stop)) return false;
        var report = member.Receiver!;
        if (report.ActiveTurn is { } active && (active.ExecutionId != stop.ExecutionId || active.ActionId != stop.ActionId)) return false;
        if (report.LastOutcome?.ActionId is { } action && action != stop.ActionId) return false;
        return !resumeCursors.TryGetValue(stop.RequestId, out var cursor) || cursor <= 0 || (report.LastHandledEventSeq ?? 0) < cursor;
    }
    private static bool SameRoute(MemberView member, ReceiverTurnStopView stop) => member.ParticipationConnectorId == stop.ConnectorId &&
        member.Receiver?.ReceiverInstanceId == stop.ReceiverInstanceId && (member.Workspace is null || member.Workspace.Generation == stop.Generation) &&
        (member.Receiver?.Workspace is null || member.Receiver.Workspace.Generation == stop.Generation);
    private bool IsPausedEntry(StopObservation item) => IsCurrentPause(item.View) && MemberFor(item.View) is { } member && IsLive(member);
    public bool IsCompactVisible => Targets.Any(IsTargetLive) || HasOwnActivity || observations.Values.Any(item => item.View.State == "requested" || IsPausedEntry(item) || IsResumePending(item.View));
    public string CompactNamesText
    {
        get
        {
            var names = Targets.Where(IsTargetLive).Select(target => (Id: target.View.MembershipId, Name: target.Label))
                .Concat(ownMembers.Where(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member) && member.Receiver is { } report &&
                    report.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser).Select(member => (Id: member.MembershipId, Name: member.Name)))
                .Concat(observations.Values.Where(item => item.View.State == "requested" || IsPausedEntry(item) || IsResumePending(item.View)).Select(item => (Id: item.View.MembershipId, Name: item.Label)))
                .DistinctBy(item => item.Id).Select(item => item.Name).ToArray();
            return string.Join("、", names.Take(2)) + (names.Length > 2 ? Loc.F("Member.0058", names.Length) : string.Empty);
        }
    }
    public bool IsCompactWaitingResponse =>
        !ownMembers.Any(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member) && member.Receiver?.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser)
        && !observations.Values.Any(item => item.View.State == "requested")
        && !Targets.Any(IsTargetLive)
        && observations.Values.Any(item => IsResumePending(item.View));
    public string CompactStateText
    {
        get
        {
            var live = ownMembers.Where(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member)).ToArray();
            if (live.Any(member => member.Receiver?.Activity == ReceiverActivities.WaitingUser))
                return Loc.T("Member.0059");
            if (live.Any(member => member.Receiver?.Activity == ReceiverActivities.Responding && member.Receiver.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable))
                return Loc.T("Member.0077");
            var responding = live.Where(member => member.Receiver?.Activity == ReceiverActivities.Responding).ToArray();
            if (responding.Length > 0)
                return responding.Any(member => member.Receiver?.ActiveTurn?.NativeProgressAt is not null)
                    ? Loc.T("Usage.0033")
                    : Loc.T("Member.TurnProcessingUnconfirmed");
            if (observations.Values.Any(item => item.View.State == "requested"))
                return Loc.T("Member.0060");
            if (Targets.FirstOrDefault(IsTargetLive) is { } liveTarget)
                return liveTarget.View.ActiveTurn.NativeProgressAt is not null
                    ? Loc.T("Usage.0033")
                    : Loc.T("Member.TurnProcessingUnconfirmed");
            return observations.Values.Any(item => IsResumePending(item.View)) ? Loc.T("Member.0062")
                : observations.Values.Any(IsPausedEntry) ? Loc.T("Member.0063")
                : Loc.T("Member.0064");
        }
    }
    public bool IsBusy { get => isBusy; private set { SetProperty(ref isBusy, value); RaiseState(); } }
    public string? Error { get => error; private set { if (value is null) errorTargetMembershipId = null; SetProperty(ref error, value); OnPropertyChanged(nameof(IsVisible)); } }
    internal string? ErrorFor(Guid? membershipId) => membershipId is { } id && errorTargetMembershipId == id ? Error : null;
    public string? UnsupportedMessage => unsupportedMessage;
    public string TargetLabel => SelectedTarget?.Label ?? string.Empty;
    public string OtherResultsText
    {
        get
        {
            var latest = observations.Values.OrderByDescending(item => item.View.RequestedAt).FirstOrDefault();
            return string.Join("\n", observations.Values
                .Where(item => SelectedTarget is { } selected
                    ? item.ProjectId != selected.View.ProjectId || !Matches(item.View, selected.View)
                    : item != latest)
                .OrderByDescending(item => item.View.RequestedAt).Take(3)
                .Select(item => item.Label + " · " + (item.View.State == "requested" ? string.Empty : Loc.F("Member.0065", item.View.RequestedAt.ToLocalTime())) + DescribeObservation(item)));
        }
    }
    public string StopButtonText => SelectedStop?.State == "requested" ? Loc.T("Member.0066") : Loc.T("Member.0067");
    public string StatusText
    {
        get
        {
            if (IsBusy) return Loc.T("Member.0068");
            if (SelectedTarget is { } target)
            {
                if (SelectedStop is { } stop) return observations.TryGetValue(stop.RequestId, out var observed) ? DescribeObservation(observed) : Describe(stop);
                return target.View.CanStop ? Loc.T("Member.0069") : Loc.T("Member.0070");
            }
            var latest = observations.Values.OrderByDescending(item => item.View.RequestedAt).FirstOrDefault();
            return latest is null ? string.Empty : latest.Label + " · " + (latest.View.State == "requested" ? string.Empty : Loc.T("Member.0071")) + DescribeObservation(latest);
        }
    }
    private ReceiverTurnStopView? SelectedStop => SelectedTarget is not { } target ? null :
        observations.Values.Where(item => item.ProjectId == target.View.ProjectId && Matches(item.View, target.View))
            .OrderByDescending(item => item.View.RequestedAt).Select(item => item.View).FirstOrDefault() ??
        (target.View.TurnStop is { } stop && Matches(stop, target.View) ? stop : null);
    private static bool Matches(ReceiverTurnStopView stop, ReceiverTurnTargetView target) =>
        stop.ExecutionId == target.ActiveTurn.ExecutionId && stop.ActionId == target.ActiveTurn.ActionId &&
        stop.MembershipId == target.MembershipId && stop.ConnectorId == target.ConnectorId &&
        stop.ReceiverInstanceId == target.ReceiverInstanceId && stop.Generation == target.Generation;
    public bool CanStop => SelectedTarget is { } target && CanStopTarget(target);
    public ICommand StopCommand { get; }
    public Func<Task>? Refresh { get; set; }

    public void ApplySnapshot(IReadOnlyList<ReceiverTurnTargetView> views, IReadOnlyList<MemberView> ownMembers,
        Guid? shownBranchId = null, IReadOnlySet<Guid>? branchSessionMemberships = null)
    {
        if (branchScope != shownBranchId)
        {
            observations.Clear(); attempts.Clear(); resumeKeys.Clear(); resumeCursors.Clear();
            Error = null;
            branchScope = shownBranchId;
            branchScopeVersion++;
        }
        nonBaseMemberships = branchSessionMemberships ?? new HashSet<Guid>();
        this.ownMembers = ownMembers;
        views = views.Where(view => view.ProjectId == projectId).ToArray();
        foreach (var foreign in observations.Values.Where(item => item.ProjectId != projectId).Select(item => item.View.RequestId).ToArray()) observations.Remove(foreign);
        var keep = SelectedTarget;
        var desired = views.Select(view =>
        {
            var current = Targets.FirstOrDefault(item => item.View.ProjectId == view.ProjectId && item.View.MembershipId == view.MembershipId &&
                item.View.ActiveTurn.ExecutionId == view.ActiveTurn.ExecutionId);
            if (current is null) current = new ReceiverTurnTargetItem(view, projectId);
            else current.Apply(view);
            if (view.TurnStop is { } stop) Remember(view.ProjectId, current.Label, stop);
            return current;
        }).ToArray();
        for (var index = 0; index < desired.Length; index++)
        {
            var old = Targets.IndexOf(desired[index]);
            if (old < 0) Targets.Insert(index, desired[index]);
            else if (old != index) Targets.Move(old, index);
        }
        while (Targets.Count > desired.Length) Targets.RemoveAt(Targets.Count - 1);
        selectedTarget = desired.FirstOrDefault(item => ReferenceEquals(item, keep)) ?? desired.FirstOrDefault();
        foreach (var member in ownMembers)
            if (member.Receiver?.TurnStop is { } stop) Remember(projectId, member.Name, stop);
        foreach (var observed in observations.Values.Where(item => item.ProjectId == projectId && item.View.State == "requested").ToArray())
            ObserveMember(observed, ownMembers.FirstOrDefault(member => member.MembershipId == observed.View.MembershipId));
        var unsupported = ownMembers.Where(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member) && member.Receiver is { } receiver &&
            receiver.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser &&
            (receiver.ActiveTurn is null || receiver.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.TurnControls)?.State != ReceiverCapabilityStates.Supported))
            .Select(member => member.Name).ToArray();
        unsupportedMessage = unsupported.Length == 0 ? null : string.Join("、", unsupported) + Loc.T("Member.0072");
        UpdatePoll();
        OnPropertyChanged(nameof(SelectedTarget));
        RaiseState();
    }
    private Task StopAsync() => SelectedTarget is { } target ? StopTargetAsync(target) : Task.CompletedTask;

    /// <summary>
    /// One friend's own stop / continue (2026-11-07 user: “干脆这里的不要思考状态了，改成在药丸上加一个停止/继续这个切换按钮”): the explicit
    /// native execution its receiver reports for this conversation, or its current confirmed pause. Same request, idempotency and
    /// confirmation rules as <see cref="StatusRows"/>; a pending request never claims the execution stopped or continued.
    /// </summary>
    public ReceiverTurnTargetItem? TargetFor(Guid membershipId) =>
        Targets.FirstOrDefault(target => target.View.ProjectId == projectId && target.View.MembershipId == membershipId);
    public bool CanStopMember(Guid membershipId) => TargetFor(membershipId) is { } target && CanStopTarget(target);
    /// <summary>A stop was sent and the receiver has not confirmed it yet (also when the turn already left the report).</summary>
    public bool IsStopRequested(Guid membershipId) => TargetFor(membershipId) is { } target
        ? StopFor(target)?.State == "requested"
        : observations.Values.Any(item => item.ProjectId == projectId && item.View.MembershipId == membershipId && item.View.State == "requested");
    public Task StopMemberAsync(Guid membershipId) => TargetFor(membershipId) is { } target ? StopTargetAsync(target) : Task.CompletedTask;

    private StopObservation? PauseFor(Guid membershipId) => observations.Values
        .Where(item => item.ProjectId == projectId && item.View.MembershipId == membershipId && (IsCurrentPause(item.View) || IsResumePending(item.View)))
        .OrderByDescending(item => item.View.RequestedAt).FirstOrDefault();
    public bool CanResumeMember(Guid membershipId) => PauseFor(membershipId) is { } pause && CanResume(pause.View);
    public Task ResumeMemberAsync(Guid membershipId) => PauseFor(membershipId) is { } pause ? ResumeAsync(pause.View) : Task.CompletedTask;

    /// <summary>What a friend's stop / continue toggle offers now, and whether it can be pressed.</summary>
    public (MemberTurnAction Action, bool Enabled) TurnFor(Guid membershipId)
    {
        if (CanStopMember(membershipId)) return (MemberTurnAction.Stop, true);
        if (IsStopRequested(membershipId)) return (MemberTurnAction.Stopping, false);
        if (PauseFor(membershipId) is { } pause)
            return IsResumePending(pause.View) ? (MemberTurnAction.Resuming, false) : (MemberTurnAction.Resume, CanResume(pause.View));
        return TargetFor(membershipId) is not null ? (MemberTurnAction.Stop, false) : (MemberTurnAction.None, false);
    }

    /// <summary>The receiver reports this friend waiting for the user's decision.</summary>
    public bool IsWaitingMember(Guid membershipId) =>
        ownMembers.Any(member => member.MembershipId == membershipId && IsLive(member) && member.Receiver?.Activity == ReceiverActivities.WaitingUser);

    /// <summary>The toggle: stop the running execution, else continue the confirmed pause.</summary>
    public Task ToggleMemberAsync(Guid membershipId) => CanStopMember(membershipId) ? StopMemberAsync(membershipId)
        : CanResumeMember(membershipId) ? ResumeMemberAsync(membershipId) : Task.CompletedTask;
    internal bool CanStopTarget(ReceiverTurnTargetItem target) => !IsBusy && !lifetime.IsCancellationRequested && Targets.Contains(target) && IsTargetLive(target) && target.View.CanStop &&
        StopFor(target)?.State is not ("requested" or "interrupted" or "already_finished");
    private ReceiverTurnStopView? StopFor(ReceiverTurnTargetItem target) =>
        observations.Values.Where(item => item.ProjectId == target.View.ProjectId && Matches(item.View, target.View))
            .OrderByDescending(item => item.View.RequestedAt).Select(item => item.View).FirstOrDefault() ??
        (target.View.TurnStop is { } stop && Matches(stop, target.View) ? stop : null);
    internal async Task StopTargetAsync(ReceiverTurnTargetItem target)
    {
        if (!CanStopTarget(target)) return;
        var scopeVersion = branchScopeVersion;
        var view = target.View;
        var currentStop = StopFor(target);
        var identity = (view.ProjectId, view.MembershipId, view.ConnectorId, view.ReceiverInstanceId, view.Generation, view.ActiveTurn.ExecutionId, view.ActiveTurn.ActionId);
        if (!attempts.TryGetValue(identity, out var attempt) || currentStop?.State == "failed")
        {
            attempt = ("stop-turn-" + Guid.NewGuid().ToString("N"), new RequestReceiverTurnStopCommand
            {
                MembershipId = view.MembershipId, ExpectedConnectorId = view.ConnectorId,
                ExpectedReceiverInstanceId = view.ReceiverInstanceId, ExpectedGeneration = view.Generation,
                ExpectedExecutionId = view.ActiveTurn.ExecutionId, ExpectedActionId = view.ActiveTurn.ActionId,
                BranchId = nonBaseMemberships.Contains(view.MembershipId) ? branchScope : null
            });
            attempts[identity] = attempt;
        }
        IsBusy = true;
        Error = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverTurnStopAsync(view.ProjectId, attempt.Command,
                new CommandOptions { IdempotencyKey = attempt.Key }));
            if (lifetime.IsCancellationRequested || scopeVersion != branchScopeVersion) return;
            Remember(view.ProjectId, target.Label, result.Data);
            UpdatePoll();
            if (Refresh is not null) await Refresh();
        }
        catch (Exception exception) { if (!lifetime.IsCancellationRequested && scopeVersion == branchScopeVersion) { errorTargetMembershipId = view.MembershipId; Error = target.Label + "：" + UiError.From(exception).Message; } }
        finally { IsBusy = false; }
    }
    internal bool CanResume(ReceiverTurnStopView stop) => !IsBusy && !lifetime.IsCancellationRequested &&
        observations.TryGetValue(stop.RequestId, out var observation) && observation.View.ResumeMessageId is null && observation.View.CanResume &&
        IsCurrentPause(observation.View) && MemberFor(observation.View) is { } member && IsLive(member) &&
        member.Receiver?.TurnStop is { CanResume: true, ResumeMessageId: null };

    internal async Task ResumeAsync(ReceiverTurnStopView stop)
    {
        if (!CanResume(stop)) return;
        var scopeVersion = branchScopeVersion;
        var observation = observations[stop.RequestId];
        if (!resumeKeys.TryGetValue(stop.RequestId, out var key)) resumeKeys[stop.RequestId] = key = "resume-turn-" + Guid.NewGuid().ToString("N");
        IsBusy = true; Error = null;
        try
        {
            var result = await gateway.AdminAsync(admin => admin.ResumeReceiverTurnAsync(projectId,
                new ResumeReceiverTurnCommand { StopRequestId = stop.RequestId }, new CommandOptions { IdempotencyKey = key }));
            if (lifetime.IsCancellationRequested || scopeVersion != branchScopeVersion) return;
            resumeCursors[stop.RequestId] = result.EventCursor;
            Remember(projectId, observation.Label, observation.View with { CanResume = false, ResumeMessageId = result.Data.MessageId });
            UpdatePoll();
            if (Refresh is not null) await Refresh();
        }
        catch (Exception exception) { if (!lifetime.IsCancellationRequested && scopeVersion == branchScopeVersion) { errorTargetMembershipId = stop.MembershipId; Error = observation.Label + "：" + UiError.From(exception).Message; } }
        finally { IsBusy = false; }
    }
    private void Remember(Guid scope, string label, ReceiverTurnStopView view)
    {
        if (observations.TryGetValue(view.RequestId, out var old) && old.View.State != "requested" && view.State == "requested") return;
        if (old?.View.ResumeMessageId is { } accepted) view = view with { ResumeMessageId = accepted, CanResume = false };
        observations[view.RequestId] = new(scope, label, view, view.State == "requested" ? old?.Notice : null);
    }
    private void ObserveMember(StopObservation observed, MemberView? member)
    {
        var receipt = member?.Receiver?.TurnStop;
        if (receipt?.RequestId == observed.View.RequestId)
        {
            Remember(observed.ProjectId, observed.Label, receipt);
            observed = observations[observed.View.RequestId];
        }
        if (observed.View.State != "requested") return;
        var report = member?.Receiver;
        var notice = member is null || member.Archived ? Loc.T("Member.0073")
            : member.ParticipationConnectorId != observed.View.ConnectorId ||
                report?.ReceiverInstanceId is { } instance && instance != observed.View.ReceiverInstanceId ||
                member.Workspace is { } workspace && workspace.Generation != observed.View.Generation
                ? Loc.T("Member.0074")
            : report is null || report.Status != ReceiverStatuses.Live || report.ExpiresAt <= DateTimeOffset.UtcNow
                ? Loc.T("Member.0075")
            : report.ActiveTurn is null || report.ActiveTurn.ExecutionId != observed.View.ExecutionId || report.ActiveTurn.ActionId != observed.View.ActionId
                ? Loc.T("Member.0076")
            : null;
        observations[observed.View.RequestId] = observed with { Notice = notice };
    }
    private async Task PollAsync()
    {
        if (polling || lifetime.IsCancellationRequested || paused) return;
        polling = true;
        try
        {
            if (branchScope is not null && Refresh is not null)
            {
                // A base-member query must never overwrite the shown branch's
                // generation/activity while waiting for a stop receipt.
                await Refresh();
                if (!lifetime.IsCancellationRequested) { UpdatePoll(); RaiseState(); }
                return;
            }
            var pending = observations.Values.Where(NeedsPoll).ToArray();
            foreach (var scope in pending.GroupBy(item => item.ProjectId))
            {
                var members = await gateway.QueryAsync((query, token) => query.GetMembersAsync(scope.Key, token), lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                if (scope.Key == projectId) ownMembers = members.Members;
                foreach (var observation in scope)
                {
                    ObserveMember(observation, members.Members.FirstOrDefault(member => member.MembershipId == observation.View.MembershipId));
                }
            }
            if (Refresh is not null) await Refresh();
            if (!lifetime.IsCancellationRequested) { UpdatePoll(); RaiseState(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!lifetime.IsCancellationRequested) { errorTargetMembershipId = null; Error = UiError.From(exception).Message; } }
        finally { polling = false; }
    }
    public void SetPaused(bool value) { paused = value; if (!value) RaiseState(); UpdatePoll(); }
    private bool NeedsPoll(StopObservation item) => item.View.State == "requested" || IsCurrentPause(item.View) || IsResumePending(item.View);
    private void UpdatePoll()
    {
        if (!paused && !lifetime.IsCancellationRequested && observations.Values.Any(NeedsPoll)) poll.Start();
        else poll.Stop();
        if (!paused && !lifetime.IsCancellationRequested && (Targets.Any(IsTargetLive) || HasOwnActivity || observations.Values.Any(IsPausedEntry))) freshness.Start();
        else freshness.Stop();
    }
    private void RaiseState()
    {
        var now = DateTimeOffset.UtcNow;
        nextExpiry = DateTimeOffset.MaxValue;
        foreach (var member in ownMembers)
            if (member.Receiver is { Status: ReceiverStatuses.Live, ExpiresAt: { } expiry }
                && expiry > now && expiry < nextExpiry) nextExpiry = expiry;
        RefreshRows();
        OnPropertyChanged(nameof(HasChoices)); OnPropertyChanged(nameof(HasTarget)); OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(TargetLabel)); OnPropertyChanged(nameof(StatusText)); OnPropertyChanged(nameof(StopButtonText));
        OnPropertyChanged(nameof(UnsupportedMessage)); OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(OtherResultsText));
        OnPropertyChanged(nameof(IsCompactVisible)); OnPropertyChanged(nameof(IsCompactWaitingResponse)); OnPropertyChanged(nameof(CompactNamesText)); OnPropertyChanged(nameof(CompactStateText));
        CommandManager.InvalidateRequerySuggested();
    }
    private void RefreshRows()
    {
        var desired = new List<(string Key, string Name, string State, ReceiverTurnTargetItem? Target, ReceiverTurnStopView? Resume)>();
        foreach (var target in Targets)
        {
            var stop = StopFor(target);
            var member = ownMembers.FirstOrDefault(member => member.MembershipId == target.View.MembershipId);
            var receiver = member is null ? null : ContractMapping.ToReceiver(member);
            var activity = receiver?.IsRetrying == true ? Loc.T("Member.0077")
                : receiver?.IsResponding == true
                    ? (receiver.IsProgressConfirmed || target.View.ActiveTurn.NativeProgressAt is not null
                        ? Loc.T("Usage.0033")
                        : Loc.T("Member.TurnProcessingUnconfirmed"))
                : receiver is not null ? receiver.Headline
                : target.View.ActiveTurn.NativeProgressAt is not null ? Loc.T("Usage.0033")
                : Loc.T("Member.TurnProcessingUnconfirmed");
            var state = stop is not null ? observations.TryGetValue(stop.RequestId, out var observed) ? DescribeObservation(observed) : Describe(stop)
                : !IsTargetLive(target) ? Loc.T("Member.0078")
                : target.View.CanStop ? activity : activity + Loc.T("Member.0079");
            desired.Add(($"active:{target.View.MembershipId:N}:{target.View.ActiveTurn.ExecutionId:N}:{target.View.ActiveTurn.ActionId}", target.Label, state, target, stop is not null && IsCurrentPause(stop) ? stop : null));
        }
        foreach (var member in ownMembers.Where(member => IsLive(member) && !ReceiverTurnFacts.IsPauseCurrent(member) && !ReceiverTurnFacts.IsConfirmedEnded(member) && member.Receiver is { } report &&
            report.Activity is ReceiverActivities.Responding or ReceiverActivities.WaitingUser &&
            !Targets.Any(target => target.View.MembershipId == member.MembershipId)))
            desired.Add(($"unsupported:{member.MembershipId:N}", member.Name, Loc.T("Member.0080"), null, null));
        foreach (var observed in observations.Values.OrderByDescending(item => item.View.RequestedAt).Take(20))
        {
            if (Targets.Any(target => Matches(observed.View, target.View))) continue;
            desired.Add(($"result:{observed.View.RequestId:N}", observed.Label,
                (observed.View.State == "requested" || IsCurrentPause(observed.View) || IsResumePending(observed.View) ? string.Empty : Loc.F("Member.0081", observed.View.RequestedAt.ToLocalTime())) + DescribeObservation(observed), null,
                IsCurrentPause(observed.View) ? observed.View : null));
        }
        for (var index = 0; index < desired.Count; index++)
        {
            var value = desired[index];
            var row = StatusRows.FirstOrDefault(item => item.Key == value.Key);
            if (row is null) { row = new ReceiverTurnStatusItem(this, value.Key); StatusRows.Insert(index, row); }
            else if (StatusRows.IndexOf(row) != index) StatusRows.Move(StatusRows.IndexOf(row), index);
            row.Update(value.Name, value.State, value.Target, value.Resume);
        }
        while (StatusRows.Count > desired.Count) StatusRows.RemoveAt(StatusRows.Count - 1);
    }
    private static string Describe(ReceiverTurnStopView view) => view.State switch
    {
        "requested" => Loc.T("Member.0082"),
        "interrupted" => view.ResumeMessageId is not null ? Loc.T("Member.0083") : view.CanResume ? Loc.T("Member.0084") : Loc.T("Member.0085"),
        "already_finished" => Loc.T("Member.0086"),
        "failed" => Loc.T("Member.0087"),
        _ => Loc.T("Member.0088")
    };
    private string DescribeObservation(StopObservation observation)
    {
        if (observation.View.State == "requested" && observation.Notice is { } notice) return notice;
        if (IsResumePending(observation.View)) return Loc.T("Member.0089");
        if (observation.View is { State: "interrupted", ResumeMessageId: null } stop)
            return !IsCurrentPause(stop) ? Loc.T("Member.0090") : CanResume(stop) ? Loc.T("Member.0084") : Loc.T("Member.0085");
        return Describe(observation.View);
    }
    public void Dispose() { lifetime.Cancel(); poll.Stop(); freshness.Stop(); }
}

public sealed class ReceiverTurnStatusItem : ObservableObject
{
    private readonly ReceiverTurnControlsViewModel owner;
    private ReceiverTurnTargetItem? target;
    private ReceiverTurnStopView? resume;
    private string name = string.Empty, stateText = string.Empty;
    internal ReceiverTurnStatusItem(ReceiverTurnControlsViewModel owner, string key)
    {
        this.owner = owner; Key = key;
        StopCommand = new RelayCommand(() => { if (target is { } current) _ = owner.StopTargetAsync(current); }, () => target is { } current && owner.CanStopTarget(current));
        ResumeCommand = new RelayCommand(() => { if (resume is { } current) _ = owner.ResumeAsync(current); }, () => resume is { } current && owner.CanResume(current));
    }
    public string Key { get; }
    public string Name => name;
    public string StateText => stateText;
    public bool HasStop => target is not null;
    public bool HasResume => resume is not null || target is not null;
    public string StartedText => target is { } current ? Loc.F("Member.0091", current.View.ActiveTurn.StartedAt.ToLocalTime()) : string.Empty;
    public ICommand StopCommand { get; }
    public ICommand ResumeCommand { get; }
    internal void Update(string name, string state, ReceiverTurnTargetItem? target, ReceiverTurnStopView? resume)
    {
        this.name = name; stateText = state; this.target = target; this.resume = resume;
        OnPropertyChanged(string.Empty);
    }
}

public sealed class ReceiverTurnTargetItem : ObservableObject
{
    private readonly Guid sourceProjectId;
    public ReceiverTurnTargetItem(ReceiverTurnTargetView view, Guid sourceProjectId) { View = view; this.sourceProjectId = sourceProjectId; }
    public ReceiverTurnTargetView View { get; private set; }
    public string Label => View.ProjectId == sourceProjectId ? View.AgentName : View.AgentName + " · 「" + View.ProjectName + "」";
    public void Apply(ReceiverTurnTargetView view) { View = view; OnPropertyChanged(nameof(Label)); }
}

/// <summary>A friend's stop / continue toggle: nothing to do, stop, stop sent, continue, continue sent.</summary>
public enum MemberTurnAction { None, Stop, Stopping, Resume, Resuming }
