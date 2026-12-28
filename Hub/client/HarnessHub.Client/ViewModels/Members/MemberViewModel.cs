using System.Globalization;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// One group member. Instances live as long as the group is open and are updated in place, so
/// every message header bound to a member follows its latest runtime state.
/// </summary>
public sealed class MemberViewModel : ObservableObject
{
    private Presence presence;
    private string statusText;
    private IReadOnlyList<RunViewModel> runs;
    private RunViewModel? selectedRun;
    private string? responsibilities;
    private IReadOnlyList<string> permissionKeys = [];
    private string? roleKey;
    private int? version;
    private Guid? membershipId;
    private Guid? participationConnectorId;
    private string? participationState;
    private string? participationContextVersion;
    private DateTimeOffset? participationUpdatedAt;
    private ReceiverStatusViewModel receiver = ReceiverStatusViewModel.NotEnabled;
    private string? harnessName;
    private string? harnessVersion;
    private string? avatarRef;
    private ImageSource? avatarImage;
    private int? activeConnectorCount;
    private DateTimeOffset? connectorLastSeenAt;
    private bool? hasActiveRuns;
    private ConnectionStatus? connection;
    private bool showThoughts = true;
    private Guid? defaultConnectorId;
    private ReceiverStatusViewModel? chatRuntimeSource;
    private ChatRuntimeViewModel? chatRuntime;
    private ReceiverHistoricalRuntime? historicalRuntime;
    private ChatRuntimeViewModel? runtimeCardSource;
    private MemberRuntimeCardViewModel? runtimeCard;
    private Overview.Work.WorkPlanViewModel? currentPlan;
    private RouteModelSettingsView? routeModelSettings;
    private AgentLifetimeCostView? lifetimeCost;
    private AgentQuotaView? quotaSource;
    private Guid? quotaConnectorId;
    private DateTimeOffset quotaBuiltAt;
    private FriendQuotaViewModel? quota;
    private Guid? scopeBranchId;
    private Guid? sourceAgentId;
    private string? cloneStartState;
    private string? cloneStartDetail;
    private ReceiverWorkspaceView? workspace;
    private string? workspaceFailureKey;
    private string? turnStatusKey;

    public MemberViewModel(
        string name,
        string role,
        Color startColor,
        Color endColor,
        Presence presence,
        string statusText,
        IReadOnlyList<RunViewModel> runs)
    {
        Name = name;
        Role = role;
        StartColor = startColor;
        EndColor = endColor;
        this.presence = presence;
        this.statusText = statusText;
        this.runs = runs;
        selectedRun = runs.FirstOrDefault();
        ObserveLanguage<MemberViewModel>(static self =>
        {
            if (self.quotaSource is { } source)
            {
                self.quota = FriendQuotaViewModel.From(source, self.ParticipationConnectorId, self.quotaBuiltAt);
            }
            self.runtimeCard = null;
            self.RefreshConnection();
            self.OnPropertyChanged(string.Empty);
        });
    }

    /// <summary>
    /// The connection the avatar dot shows (see <see cref="ConnectionStatus.Evaluate"/>). Null when nothing
    /// is known (e.g. a friend who left), so no dot is drawn; demo members never claim a connection.
    /// </summary>
    public ConnectionStatus? Connection => AgentId is null ? ConnectionStatus.DemoMember : connection;

    public ConnectionState? ConnectionDot => Connection?.State;

    public string? ConnectionText => Connection?.Text;

    public string? ConnectionAccessibleText => Connection?.AccessibleText;

    /// <summary>One compact, truthful line shared by hover, friend details and work details.</summary>
    public string CompactStatusLine
    {
        get
        {
            if (workspace is { State: "failed" })
                return MemberRuntimeCardViewModel.FormatStatusLine(ChatStatusText);
            if (ConnectionDot is ConnectionState.NotConnected or ConnectionState.NotSeen or ConnectionState.Lost)
                return MemberRuntimeCardViewModel.FormatStatusLine(ConnectionText);
            // Preserve the actual receiver state ahead of generic connection/participation labels.
            if (Receiver.HasReport && (ConnectionText is null || Receiver.Tone != ReceiverTone.Ready ||
                Receiver.IsPaused || Receiver.IsCurrentTurnEnded))
                return MemberRuntimeCardViewModel.FormatStatusLine(ChatStatusText);
            return MemberRuntimeCardViewModel.FormatStatusLine(ConnectionText, VisibleStatusText);
        }
    }

    /// <summary>Compact direct-chat header: the current route's receiver state, else known connection state.</summary>
    public ReceiverWorkspaceView? Workspace => workspace;

    internal bool HasWorkspaceFailure => workspaceFailureKey is not null || workspace is { State: "failed" };

    /// <summary>
    /// Single canonical short member status label shared by member list rows and hover cards.
    /// </summary>
    public string MemberStatusText => ResolveMemberStatusText(fallbackState: null);

    internal string ResolveMemberStatusText(string? fallbackState = null)
    {
        if (workspaceFailureKey is not null)
            return Loc.T(workspaceFailureKey);
        if (workspace is { State: "failed" })
            return Loc.T(WorkspaceFailureRow.ShortStatusKeyFor(
                WorkspaceMemberViewModel.Confirmed(workspace)?.ErrorCode ?? workspace.Applied?.ErrorCode,
                requiresSelection: false));

        if (Receiver.HasReport)
        {
            if (Receiver.IsStopped) return Loc.T("Chat.0083");
            if (!Receiver.IsLive || Receiver.Tone == ReceiverTone.Lost) return Loc.T("Member.0212");
            if (Receiver.Tone == ReceiverTone.Problem) return Receiver.Headline;
            if (turnStatusKey is not null) return Loc.T(turnStatusKey);
            if (Receiver.IsPaused) return Loc.T("Member.0063");
            if (Receiver.Tone is ReceiverTone.Attention or ReceiverTone.Active)
                return Receiver.Headline;
            if (Receiver.IsLive && Receiver.Tone is ReceiverTone.Ready or ReceiverTone.Quiet)
                return Loc.T("Member.0246");
            return !string.IsNullOrWhiteSpace(fallbackState) ? fallbackState : CompactStatusLine;
        }

        if (IsUnavailable)
            return !string.IsNullOrWhiteSpace(fallbackState) ? fallbackState : CompactStatusLine;
        if (string.Equals(CloneStartState, "failed", StringComparison.OrdinalIgnoreCase))
            return CloneBadgeText ?? CompactStatusLine;
        if (ConnectionDot is ConnectionState.NotConnected or ConnectionState.NotSeen
            or ConnectionState.Lost or ConnectionState.Blocked)
            return ConnectionText ?? CompactStatusLine;
        if (string.Equals(ParticipationState, "blocked", StringComparison.OrdinalIgnoreCase))
            return Loc.T("Branch.0008");
        if (turnStatusKey is not null)
            return Loc.T(turnStatusKey);
        if (IsAutoParticipating && ConnectionDot == ConnectionState.Ready)
            return Loc.T("Member.0246");
        if (ConnectionDot is ConnectionState.Busy or ConnectionState.WaitingUser)
            return ChatStatusText;

        if (!string.IsNullOrWhiteSpace(StatusText))
            return StatusText;

        return !string.IsNullOrWhiteSpace(fallbackState) ? fallbackState
            : !string.IsNullOrWhiteSpace(ChatStatusText) ? ChatStatusText
            : !string.IsNullOrWhiteSpace(CompactStatusLine) ? CompactStatusLine
            : Loc.T("Usage.0030");
    }

    internal void UpdateWorkspaceFailureKey(string? key)
    {
        if (string.Equals(workspaceFailureKey, key, StringComparison.Ordinal)) return;
        workspaceFailureKey = key;
        runtimeCard = null;
        OnPropertyChanged(nameof(MemberStatusText));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    internal void UpdateTurnStatusKey(string? key)
    {
        if (string.Equals(turnStatusKey, key, StringComparison.Ordinal)) return;
        turnStatusKey = key;
        runtimeCard = null;
        OnPropertyChanged(nameof(MemberStatusText));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    public string ChatStatusText => workspace is { State: "failed" }
        ? WorkspaceMemberViewModel.FailureText(WorkspaceMemberViewModel.Confirmed(workspace)?.ErrorCode ?? workspace.Applied?.ErrorCode)
        : AgentId is not null && Receiver.HasReport
        ? Receiver.IsPaused || Receiver.IsCurrentTurnEnded ? Receiver.Headline
        : Receiver.IsProgressConfirmed ? Loc.T("Usage.0033")
        : Receiver.IsResponding ? Loc.T("Member.TurnProcessingUnconfirmed")
        : Receiver.IsLive && Receiver.Tone == ReceiverTone.Ready ? Loc.T("Member.0246") : Receiver.Headline
        : ConnectionDot switch
        {
            ConnectionState.Ready => Loc.T("Member.0228"),
            ConnectionState.Busy => Loc.T("Chat.0090"),
            ConnectionState.WaitingUser => Loc.T("Member.0059"),
            ConnectionState.Blocked => Loc.T("Branch.0008"),
            _ => ConnectionText ?? Loc.T("Usage.0037")
        };

    public string ChatStatusDetail => workspace is { State: "failed" }
        ? WorkspaceMemberViewModel.FailureText(WorkspaceMemberViewModel.Confirmed(workspace)?.ErrorCode ?? workspace.Applied?.ErrorCode)
        : AgentId is not null && Receiver.HasReport
        ? Receiver.AccessibleText
        : ConnectionAccessibleText ?? Loc.T("Member.0302");

    public ConnectionState? ChatStatusState => workspace is { State: "failed" }
        ? ConnectionState.Blocked
        : AgentId is null || !Receiver.HasReport
        ? ConnectionDot
        : Receiver.Tone switch
        {
            ReceiverTone.Ready => ConnectionState.Ready,
            ReceiverTone.Active => ConnectionState.Busy,
            ReceiverTone.Attention => ConnectionState.WaitingUser,
            ReceiverTone.Problem => ConnectionState.Blocked,
            ReceiverTone.Lost => ConnectionState.Lost,
            _ => ConnectionState.NotSeen
        };

    internal void UpdateWorkspace(ReceiverWorkspaceView? value)
    {
        if (Equals(workspace, value)) return;
        if (workspace is { State: "failed" } && value is not null && !string.Equals(value.State, "failed", StringComparison.OrdinalIgnoreCase))
            workspaceFailureKey = null;
        workspace = value;
        runtimeCard = null;
        OnPropertyChanged(nameof(Workspace));
        OnPropertyChanged(nameof(CompactStatusLine));
        OnPropertyChanged(nameof(ChatStatusText));
        OnPropertyChanged(nameof(MemberStatusText));
        OnPropertyChanged(nameof(ChatStatusDetail));
        OnPropertyChanged(nameof(ChatStatusState));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>
    /// Sets what the dot is computed from and re-evaluates it. <paramref name="activeRuns"/> is null when
    /// unknown (team friend list), true / false when the open group reported its runs.
    /// </summary>
    public void UpdateConnection(int? connectors, DateTimeOffset? lastSeenAt, bool? activeRuns)
    {
        activeConnectorCount = connectors;
        connectorLastSeenAt = lastSeenAt;
        hasActiveRuns = activeRuns;
        RefreshConnection();
    }

    /// <summary>Re-evaluates the dot with the current time: "recently seen" expires without any new data.</summary>
    public void RefreshConnection()
    {
        var next = ConnectionStatus.Evaluate(activeConnectorCount, connectorLastSeenAt, receiver, hasActiveRuns, DateTimeOffset.UtcNow);
        var changed = next != connection;
        connection = next;
        // The relative time can change while the avatar dot stays the same.
        OnPropertyChanged(nameof(FriendConnectionSummary));
        if (!changed) return;

        runtimeCard = null;
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(ConnectionDot));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ConnectionAccessibleText));
        OnPropertyChanged(nameof(CompactStatusLine));
        OnPropertyChanged(nameof(ChatStatusText));
        OnPropertyChanged(nameof(MemberStatusText));
        OnPropertyChanged(nameof(ChatStatusState));
        OnPropertyChanged(nameof(ChatStatusDetail));
        OnPropertyChanged(nameof(RailSubtitle));
        OnPropertyChanged(nameof(MemberTip));
        OnPropertyChanged(nameof(AccessibleSummary));
        OnPropertyChanged(nameof(AccessibleName));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>Service avatar reference as stored (e.g. <c>avatar:…png</c>); null when the friend has none.</summary>
    public string? AvatarRef => avatarRef;

    /// <summary>Loaded picture for <see cref="AvatarRef"/>; null shows the initial (no avatar, missing or unreadable file).</summary>
    public ImageSource? AvatarImage
    {
        get => avatarImage;
        private set => SetProperty(ref avatarImage, value);
    }

    /// <summary>
    /// Follows a new avatar reference. The picture loads off the UI thread; the previous one stays until
    /// it arrives, and a late result for a reference that was replaced meanwhile is dropped.
    /// </summary>
    public void SetAvatar(string? newRef, AvatarStore? store)
    {
        newRef = string.IsNullOrEmpty(newRef) ? null : newRef;
        if (newRef == avatarRef)
        {
            return;
        }

        avatarRef = newRef;
        OnPropertyChanged(nameof(AvatarRef));
        if (newRef is null || store is null)
        {
            AvatarImage = null;
            return;
        }

        if (store.TryGetLoaded(newRef, out var loaded))
        {
            AvatarImage = loaded;
            return;
        }

        _ = LoadAvatarAsync(newRef, store);
    }

    private async Task LoadAvatarAsync(string reference, AvatarStore store)
    {
        ImageSource? image;
        try
        {
            image = await store.LoadAsync(reference);
        }
        catch (Exception)
        {
            // A picture that cannot be read falls back to the initial; it never breaks the member.
            image = null;
        }

        if (avatarRef == reference)
        {
            AvatarImage = image;
        }
    }

    /// <summary>Service identity; null for demo members.</summary>
    public Guid? AgentId { get; init; }

    /// <summary>Current membership generation; null for demo / manual members.</summary>
    public Guid? MembershipId
    {
        get => membershipId;
        init => membershipId = value;
    }

    public Guid? ScopeBranchId
    {
        get => scopeBranchId;
        init => scopeBranchId = value;
    }

    public Guid? SourceAgentId
    {
        get => sourceAgentId;
        init => sourceAgentId = value;
    }

    public bool IsClone => ScopeBranchId is not null || SourceAgentId is not null;

    public string? CloneStartState
    {
        get => cloneStartState;
        init => cloneStartState = value;
    }

    public string? CloneStartDetail
    {
        get => cloneStartDetail;
        init => cloneStartDetail = value;
    }

    public string? CloneBadgeText => IsClone ? CloneStartState switch
    {
        "pending" => Loc.T("Member.0303"),
        "starting" => Loc.T("Member.0304"),
        "failed" => Loc.T("Member.0305"),
        _ => Loc.T("Usage.0129")
    } : null;

    internal void UpdateCloneState(Guid? scopeBranch, Guid? sourceAgent, string? startState, string? startDetail)
    {
        if (scopeBranchId == scopeBranch && sourceAgentId == sourceAgent
            && string.Equals(cloneStartState, startState, StringComparison.Ordinal)
            && string.Equals(cloneStartDetail, startDetail, StringComparison.Ordinal))
            return;
        scopeBranchId = scopeBranch;
        sourceAgentId = sourceAgent;
        cloneStartState = startState;
        cloneStartDetail = startDetail;
        runtimeCard = null;
        OnPropertyChanged(nameof(ScopeBranchId));
        OnPropertyChanged(nameof(SourceAgentId));
        OnPropertyChanged(nameof(IsClone));
        OnPropertyChanged(nameof(CloneStartState));
        OnPropertyChanged(nameof(CloneStartDetail));
        OnPropertyChanged(nameof(CloneBadgeText));
        OnPropertyChanged(nameof(MemberStatusText));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>Selected automatic-participation connector; null means manual.</summary>
    public Guid? ParticipationConnectorId
    {
        get => participationConnectorId;
        init => participationConnectorId = value;
    }

    public bool IsAutoParticipating => ParticipationConnectorId is not null;

    public string? ParticipationState
    {
        get => participationState;
        init => participationState = value;
    }

    public string? ParticipationContextVersion
    {
        get => participationContextVersion;
        init => participationContextVersion = value;
    }

    public DateTimeOffset? ParticipationUpdatedAt
    {
        get => participationUpdatedAt;
        init => participationUpdatedAt = value;
    }

    /// <summary>Automatic receiver for this group; "not enabled" / "no information" until a real report exists.</summary>
    public ReceiverStatusViewModel Receiver
    {
        get => receiver;
        init => receiver = value;
    }

    /// <summary>
    /// The chat-level runtime of this friend's latest turn in this conversation, from the receiver report
    /// (acp-participation §15.1); null when the receiver never sent one. Not a legacy task run.
    /// </summary>
    public ChatRuntimeViewModel? ChatRuntime
    {
        get
        {
            if (!ReferenceEquals(chatRuntimeSource, receiver))
            {
                chatRuntimeSource = receiver;
                chatRuntime = receiver.Runtime is { } runtime ? new ChatRuntimeViewModel(runtime, receiver.IsLive) : null;
            }

            return chatRuntime;
        }
    }

    public bool HasChatRuntime => ChatRuntime is not null;

    public ReceiverHistoricalRuntime? HistoricalRuntime
    {
        get => historicalRuntime;
        init => historicalRuntime = value;
    }

    internal void UpdateHistoricalRuntime(ReceiverHistoricalRuntime? value)
    {
        if (Equals(historicalRuntime, value)) return;
        historicalRuntime = value;
        runtimeCard = null;
        OnPropertyChanged(nameof(HistoricalRuntime));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>
    /// What this conversation's route is configured to use (receiver-route-model-settings.md §4), read-only.
    /// The hover card falls back to it only while the receiver reported no runtime at all; null until read.
    /// </summary>
    public RouteModelSettingsView? RouteModelSettings => routeModelSettings;

    /// <summary>Applies a fresh route configuration read; the cached hover card is rebuilt when it changed.</summary>
    internal void UpdateRouteModelSettings(RouteModelSettingsView? value)
    {
        if (Equals(routeModelSettings, value)) return;
        routeModelSettings = value;
        runtimeCard = null;
        OnPropertyChanged(nameof(RouteModelSettings));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>Current conversation work plan for this member, when open in a group; null outside a group.</summary>
    public Overview.Work.WorkPlanViewModel? CurrentPlan => currentPlan;

    internal void UpdateCurrentPlan(Overview.Work.WorkPlanViewModel? value)
    {
        if (ReferenceEquals(currentPlan, value)) return;
        var prevStep = currentPlan?.Current;
        var nextStep = value?.Current;
        var prevSame = prevStep?.Id == nextStep?.Id
            && prevStep?.Text == nextStep?.Text
            && prevStep?.Status == nextStep?.Status
            && prevStep?.Index == nextStep?.Index
            && prevStep?.Total == nextStep?.Total
            && prevStep?.IsActive == nextStep?.IsActive;
        currentPlan = value;
        if (!prevSame)
        {
            runtimeCard = null;
            OnPropertyChanged(nameof(CurrentPlan));
            OnPropertyChanged(nameof(RuntimeCard));
        }
    }

    /// <summary>
    /// The shared avatar hover card for this friend (2026-11-08), built from the same current-branch chat
    /// projection the chat header uses. Includes the member's live work plan when open in a group.
    /// </summary>
    public MemberRuntimeCardViewModel RuntimeCard
    {
        get
        {
            var runtime = ChatRuntime;
            if (runtimeCard is null || !ReferenceEquals(runtimeCardSource, runtime))
            {
                runtimeCardSource = runtime;
                runtimeCard = new MemberRuntimeCardViewModel(this, runtime, plan: currentPlan);
            }

            return runtimeCard;
        }
    }

    /// <summary>Friend identity lifetime; independent of any project's selected connector or runtime.</summary>
    public AgentLifetimeCostView? LifetimeCost => lifetimeCost;

    public string LifetimeCostText => ReceiverCostText.Estimate(lifetimeCost?.Estimate);

    public string LifetimeCostNote => lifetimeCost?.Estimate is { Quality: "estimated", Amounts.Count: > 0 }
        ? Loc.T("Member.0306")
        : Loc.T("Member.0307");

    public string LifetimeCostUpdatedText => lifetimeCost?.UpdatedAt is { } at
        ? Loc.F("Member.0308", at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
        : Loc.T("Member.0309");

    public string? LifetimeCostFrozenNote => lifetimeCost?.IsFrozen == true
        ? Loc.T("Member.0310")
        : null;

    public string LifetimeCostAccessibleText => Loc.F("Member.0311", LifetimeCostText, LifetimeCostNote, LifetimeCostUpdatedText, LifetimeCostFrozenNote);

    public void UpdateLifetimeCost(AgentLifetimeCostView? value)
    {
        // Missing fields from an older/limited query must not erase an already known lifetime.
        // Independent group and team refreshes may also complete out of order.
        if (value is null && lifetimeCost is not null ||
            value?.UpdatedAt is null && lifetimeCost?.UpdatedAt is not null ||
            value?.UpdatedAt is { } incoming && lifetimeCost?.UpdatedAt is { } current && incoming < current ||
            Equals(lifetimeCost, value)) return;
        // A fresh transport response owns a new amounts array even if every
        // currency and the observation metadata are identical.
        if (value is not null && lifetimeCost is { } previous
            && value.UpdatedAt == previous.UpdatedAt && value.IsFrozen == previous.IsFrozen
            && value.Estimate with { Amounts = previous.Estimate.Amounts } == previous.Estimate
            && value.Estimate.Amounts.SequenceEqual(previous.Estimate.Amounts)) return;
        lifetimeCost = value;
        OnPropertyChanged(nameof(LifetimeCost));
        OnPropertyChanged(nameof(LifetimeCostText));
        OnPropertyChanged(nameof(LifetimeCostNote));
        OnPropertyChanged(nameof(LifetimeCostUpdatedText));
        OnPropertyChanged(nameof(LifetimeCostFrozenNote));
        OnPropertyChanged(nameof(LifetimeCostAccessibleText));
    }

    /// <summary>
    /// Account-level remaining quota per connector (receiver-quotas.md); null until a receiver has synced one.
    /// Independent of runs, chat runtime and the selected route, like the lifetime cost.
    /// </summary>
    public FriendQuotaViewModel? Quota => quota;

    public bool HasQuota => quota is { HasSources: true };

    /// <summary>The last accepted contract value, so team refreshes can pass it on to live group members.</summary>
    public AgentQuotaView? QuotaView => quotaSource;

    public string QuotaAbsentText => Loc.T("Member.0312");

    public string QuotaAccessibleText => HasQuota ? quota!.AccessibleText : Loc.T("Member.0313") + QuotaAbsentText;

    public void UpdateQuota(AgentQuotaView? value) => UpdateQuota(value, DateTimeOffset.UtcNow);

    /// <summary>
    /// Null (older Hub / limited query) never erases a known quota, and a refresh whose newest source is older than
    /// the shown one is a late reply. Unchanged content is rebuilt at most every 30 s so countdowns and "过期" advance
    /// with the periodic friend refresh.
    /// </summary>
    public void UpdateQuota(AgentQuotaView? value, DateTimeOffset now)
    {
        if (value is null) return;
        if (quotaConnectorId == ParticipationConnectorId && now - quotaBuiltAt < TimeSpan.FromSeconds(30)
            && SameQuota(quotaSource, value)) return;
        var incomingNewest = value.Sources.Count == 0 ? (DateTimeOffset?)null : value.Sources.Max(source => source.ReceivedAt);
        var currentNewest = quotaSource is { Sources.Count: > 0 } current ? current.Sources.Max(source => source.ReceivedAt) : (DateTimeOffset?)null;
        if (incomingNewest is { } incoming && currentNewest is { } shown && incoming < shown) return;
        quotaSource = value;
        quotaConnectorId = ParticipationConnectorId;
        quotaBuiltAt = now;
        quota = FriendQuotaViewModel.From(value, ParticipationConnectorId, now);
        runtimeCard = null;
        OnPropertyChanged(nameof(Quota));
        OnPropertyChanged(nameof(HasQuota));
        OnPropertyChanged(nameof(QuotaAccessibleText));
        OnPropertyChanged(nameof(RuntimeCard));
    }

    // Compare the ordered connector and meter lists directly. Serializing these
    // on the Dispatcher for every copy of a team member creates large strings.
    private static bool SameQuota(AgentQuotaView? current, AgentQuotaView next)
    {
        if (ReferenceEquals(current, next)) return true;
        if (current is null || current.Sources.Count != next.Sources.Count) return false;
        for (var i = 0; i < next.Sources.Count; i++)
        {
            var a = current.Sources[i];
            var b = next.Sources[i];
            if (a.ConnectorId != b.ConnectorId || a.HarnessName != b.HarnessName
                || a.Live != b.Live || a.ReceivedAt != b.ReceivedAt
                || a.Snapshot.ObservedAt != b.Snapshot.ObservedAt || a.Snapshot.Plan != b.Snapshot.Plan
                || a.Snapshot.StaleAfterSeconds != b.Snapshot.StaleAfterSeconds || a.Snapshot.Error != b.Snapshot.Error
                || !a.Snapshot.Meters.SequenceEqual(b.Snapshot.Meters)) return false;
        }
        return true;
    }

    /// <summary>Shown in the detail when there is neither a run nor a chat runtime: why nothing is shown (never as 0).</summary>
    public string ChatRuntimeAbsentText => !IsAutoParticipating
        ? Loc.T("Member.0314")
        : Receiver.HasReport
            ? Loc.T("Member.0315")
            : Loc.T("Member.0316");

    /// <summary>The friend's 显示思考过程 switch as the service last reported it (default on).</summary>
    public bool ShowThoughts
    {
        get => showThoughts;
        init => showThoughts = value;
    }

    private bool hidingThoughts;
    public bool CanDisplayThoughts => ShowThoughts && !hidingThoughts;

    internal void ApplyThoughtPreference(bool? confirmed, bool hiding)
    {
        hidingThoughts = hiding;
        if (confirmed is bool value && ShowThoughts != value) SetShowThoughts(value);
        else OnPropertyChanged(nameof(CanDisplayThoughts));
    }

    public void SetShowThoughts(bool value)
    {
        if (showThoughts != value)
        {
            showThoughts = value;
            OnPropertyChanged(nameof(ShowThoughts));
            OnPropertyChanged(nameof(CanDisplayThoughts));
        }
    }

    /// <summary>The friend's default receiver connector id, when configured.</summary>
    public Guid? DefaultConnectorId
    {
        get => defaultConnectorId;
        init => defaultConnectorId = value;
    }

    public void SetDefaultConnectorId(Guid? value)
    {
        if (defaultConnectorId != value)
        {
            defaultConnectorId = value;
            OnPropertyChanged(nameof(DefaultConnectorId));
        }
    }

    public string ParticipationText
    {
        get
        {
            if (!IsAutoParticipating)
            {
                return Loc.T("Member.0317");
            }

            // The receiver line below says what is happening now; an old receipt state would contradict it.
            if (Receiver.HasReport)
            {
                return Loc.T("Member.0318");
            }

            return ParticipationState switch
            {
                "loaded" => Loc.T("Member.0319"),
                "waiting" => Loc.T("Member.0320"),
                "blocked" => Loc.T("Member.0321"),
                _ => Loc.T("Member.0322")
            };
        }
    }

    /// <summary>Service version used for optimistic profile edits; null for demo members.</summary>
    public int? Version
    {
        get => version;
        init => version = value;
    }

    public string Name { get; private set; }

    public string Initial => Name[..1];

    public string Role { get; private set; }

    /// <summary>Service role key (lead / developer / reviewer or a custom-… key); null for demo members.</summary>
    public string? RoleKey
    {
        get => roleKey;
        init => roleKey = value;
    }

    public Color StartColor { get; }

    public Color EndColor { get; }

    public Presence Presence => presence;

    public string PresenceText => Presence switch
    {
        Presence.Working => Loc.T("Usage.0033"),
        Presence.Waiting => Loc.T("Ui.0055"),
        Presence.Unavailable => Loc.T("Member.0323"),
        _ => Loc.T("Usage.0030")
    };

    /// <summary>Human status line, e.g. "正在实现 PhaseTransition".</summary>
    public string StatusText => statusText;

    public string? HarnessName
    {
        get => harnessName;
        init => harnessName = value;
    }

    public string? HarnessVersion
    {
        get => harnessVersion;
        init => harnessVersion = value;
    }

    public string HarnessText => HarnessName is null
        ? Loc.T("Conn.0084")
        : HarnessVersion is null ? Loc.F("Member.0324", HarnessName) : $"{HarnessName} {HarnessVersion}";

    public string FriendConnectionSummary
    {
        get
        {
            var harness = string.IsNullOrWhiteSpace(HarnessName) ? null
                : string.IsNullOrWhiteSpace(HarnessVersion) ? HarnessName : $"{HarnessName} {HarnessVersion}";
            var seen = connectorLastSeenAt is { } at ? FormatLastSeen(at) : null;
            var state = seen is null || ConnectionDot is ConnectionState.NotConnected or ConnectionState.NotSeen or ConnectionState.Lost
                ? ConnectionText : null;
            return string.Join(" · ", new[] { harness, state, seen }.Where(part => !string.IsNullOrWhiteSpace(part)));
        }
    }

    internal static string FormatLastSeen(DateTimeOffset seen)
    {
        var ago = DateTimeOffset.Now - seen;
        return ago switch
        {
            { TotalMinutes: < 1 } => Loc.T("Conn.0088"),
            { TotalHours: < 1 } => Loc.F("Conn.0089", (int)ago.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("Conn.0090", (int)ago.TotalHours),
            _ => Loc.F("Conn.0091", seen.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture))
        };
    }

    public string? Responsibilities
    {
        get => responsibilities;
        init => responsibilities = value;
    }

    /// <summary>The service's permission keys, kept raw: the only source for what this friend may do.</summary>
    public IReadOnlyList<string> PermissionKeys
    {
        get => permissionKeys;
        init => permissionKeys = value;
    }

    /// <summary>What this friend may do in groups, as readable labels.</summary>
    public IReadOnlyList<string> Permissions => PermissionKeys.Select(Data.ContractMapping.PermissionLabel).ToList();

    public bool HasPermissions => PermissionKeys.Count > 0;

    /// <summary>Holds a (legacy) task-owning permission.</summary>
    public bool CanOwnTasks => PermissionSets.CanOwnTasks(PermissionKeys);

    /// <summary>Holds the (legacy) formal review permission.</summary>
    public bool CanReview => PermissionSets.CanReview(PermissionKeys);

    public bool CanAnswerStructured => PermissionSets.CanAnswerStructured(PermissionKeys);

    /// <summary>Name of the restricted preset this friend uses, if any.</summary>
    public string? PresetName => PermissionSets.PresetName(PermissionKeys);

    public IReadOnlyList<RunViewModel> Runs => runs;

    public bool HasRuns => Runs.Count > 0;

    public bool HasMultipleRuns => Runs.Count > 1;

    public RunViewModel? PrimaryRun => Runs.FirstOrDefault();

    public string? OtherRunsText => Runs.Count > 1 ? Loc.F("Member.0325", Runs.Count - 1) : null;

    public RunViewModel? SelectedRun
    {
        get => selectedRun;
        set => SetProperty(ref selectedRun, value);
    }

    public bool IsBusy => !Receiver.IsPaused && !Receiver.IsCurrentTurnEnded && (Presence is Presence.Working or Presence.Waiting ||
        Receiver.IsResponding || Receiver.IsRetrying || Receiver.IsQueued || Receiver.IsStarting ||
        Receiver.IsLive && Receiver.ActiveTurn is not null);

    public bool IsUnavailable => Presence == Presence.Unavailable;

    /// <summary>
    /// Status worth showing; members with nothing running show no execution line rather than "空闲".
    /// An invited friend whose access point reported a receipt still gets one, so "已接入" is visible
    /// instead of a blank row that reads like offline.
    /// </summary>
    public string? VisibleStatusText
    {
        get
        {
            if (StatusText.Length > 0)
            {
                return StatusText;
            }

            return Presence == Presence.Idle && !HasRuns ? ParticipationLine : null;
        }
    }

    /// <summary>
    /// The receiver report when there is one, else the latest automatic-participation receipt
    /// (waiting / loaded / blocked plus when it came). Never a claim that a model is online.
    /// </summary>
    public string? ParticipationLine
    {
        get
        {
            if (!IsAutoParticipating)
            {
                return null;
            }

            if (Receiver.HasReport)
            {
                return Receiver.ShortLine;
            }

            var state = ParticipationState switch
            {
                "loaded" => Loc.T("Member.0326"),
                "waiting" => Loc.T("Member.0327"),
                "blocked" => Loc.T("Ui.0059"),
                _ => Loc.T("Member.0328")
            };

            return ParticipationUpdatedAt is { } reportedAt
                ? Loc.F("Member.0329", state, RelativeText(reportedAt))
                : Loc.F("Member.0330", state);
        }
    }

    private static string RelativeText(DateTimeOffset at)
    {
        var ago = DateTimeOffset.Now - at;
        return ago switch
        {
            { TotalMinutes: < 1 } => Loc.T("Member.0331"),
            { TotalHours: < 1 } => Loc.F("Member.0332", (int)ago.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("Member.0333", (int)ago.TotalHours),
            _ => at.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// One line under the name in chat, e.g. "Model-A · high · 上下文 24k / 128k". Without a legacy task run it
    /// falls back to the chat-level runtime of the latest turn.
    /// </summary>
    public string? InlineRuntimeText => PrimaryRun switch
    {
        null => ChatRuntime?.InlineText,
        { Snapshot.Context.UsedTokens.Value: null } run => run.ModelSummary,
        var run => Loc.F("Member.0334", run.ModelSummary, run.ContextText)
    };

    /// <summary>Hover text for avatars: name, connection, plus what they are up to when busy.</summary>
    public string MemberTip => string.Join(" · ", new[] { Name, ConnectionText, VisibleStatusText }.Where(part => !string.IsNullOrEmpty(part)));

    public string AccessibleSummary => string.Join("，", new[] { Name, ConnectionText, VisibleStatusText }.Where(part => !string.IsNullOrEmpty(part)));

    /// <summary>Friend list subtitle: the run / receiver line when there is one, else the connection in words.</summary>
    public string? RailSubtitle => VisibleStatusText ?? ConnectionText;

    /// <summary>Name read for list items (shared with groups in the side list).</summary>
    public string AccessibleName => AccessibleSummary;

    /// <summary>Screen readers announce list items by their text.</summary>
    public override string ToString() => AccessibleSummary;

    /// <summary>Applies profile/role edits in place so open chat headers and the profile page follow.</summary>
    public void UpdateProfile(
        string newName,
        string newRole,
        string newRoleKey,
        string? newResponsibilities,
        IReadOnlyList<string> newPermissionKeys,
        int version,
        Guid? newMembershipId = null,
        Guid? newParticipationConnectorId = null,
        string? newParticipationState = null,
        string? newParticipationContextVersion = null,
        DateTimeOffset? newParticipationUpdatedAt = null)
    {
        if (string.Equals(Name, newName, StringComparison.Ordinal) &&
            string.Equals(Role, newRole, StringComparison.Ordinal) &&
            string.Equals(RoleKey, newRoleKey, StringComparison.Ordinal) &&
            string.Equals(Responsibilities, newResponsibilities, StringComparison.Ordinal) &&
            PermissionKeys.SequenceEqual(newPermissionKeys) &&
            Version == version &&
            MembershipId == newMembershipId &&
            ParticipationConnectorId == newParticipationConnectorId &&
            ParticipationState == newParticipationState &&
            ParticipationContextVersion == newParticipationContextVersion &&
            ParticipationUpdatedAt == newParticipationUpdatedAt)
        {
            return;
        }

        Name = newName;
        Role = newRole;
        roleKey = newRoleKey;
        responsibilities = newResponsibilities;
        permissionKeys = newPermissionKeys;
        this.version = version;
        membershipId = newMembershipId;
        participationConnectorId = newParticipationConnectorId;
        participationState = newParticipationState;
        participationContextVersion = newParticipationContextVersion;
        participationUpdatedAt = newParticipationUpdatedAt;
        runtimeCard = null;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Replaces the receiver picture; bindings refresh only when what is shown changed.</summary>
    public void UpdateReceiver(ReceiverStatusViewModel newReceiver)
    {
        var sameStatus = receiver.AccessibleText == newReceiver.AccessibleText &&
            receiver.ImplementationText == newReceiver.ImplementationText &&
            receiver.ReceiverInstanceId == newReceiver.ReceiverInstanceId &&
            receiver.HasReport == newReceiver.HasReport &&
            receiver.Tone == newReceiver.Tone &&
            receiver.IsLive == newReceiver.IsLive &&
            receiver.IsResponding == newReceiver.IsResponding &&
            receiver.IsRetrying == newReceiver.IsRetrying &&
            receiver.IsQueued == newReceiver.IsQueued &&
            receiver.IsStarting == newReceiver.IsStarting &&
            receiver.IsWaitingUser == newReceiver.IsWaitingUser &&
            receiver.IsStopped == newReceiver.IsStopped &&
            receiver.IsPaused == newReceiver.IsPaused &&
            receiver.IsCurrentTurnEnded == newReceiver.IsCurrentTurnEnded &&
            receiver.SessionState == newReceiver.SessionState &&
            Equals(receiver.Workspace, newReceiver.Workspace) &&
            receiver.ActivitySince == newReceiver.ActivitySince &&
            Equals(receiver.ActiveTurn, newReceiver.ActiveTurn) &&
            Equals(receiver.TurnStop, newReceiver.TurnStop) &&
            Equals(receiver.LastOutcome, newReceiver.LastOutcome) &&
            receiver.StoppedAt == newReceiver.StoppedAt &&
            receiver.Capabilities.SequenceEqual(newReceiver.Capabilities);
        if (sameStatus)
        {
            if (!Equals(receiver.Runtime, newReceiver.Runtime))
            {
                // Token and usage samples change much more often than the author's
                // identity, connection and turn. Only the runtime surfaces depend on them.
                var hadRuntime = receiver.Runtime is not null;
                receiver = newReceiver;
                OnPropertyChanged(nameof(Receiver));
                OnPropertyChanged(nameof(ChatRuntime));
                if (hadRuntime != (receiver.Runtime is not null)) OnPropertyChanged(nameof(HasChatRuntime));
                OnPropertyChanged(nameof(InlineRuntimeText));
                OnPropertyChanged(nameof(RuntimeCard));
                return;
            }
            if (receiver.ReportedAt == newReceiver.ReportedAt && receiver.ExpiresAt == newReceiver.ExpiresAt) return;
            // Keep the new lease for expiry and plan attribution without rebuilding
            // runtime cards or re-binding every visible message by this author.
            if (ReferenceEquals(chatRuntimeSource, receiver)) chatRuntimeSource = newReceiver;
            receiver = newReceiver;
            OnPropertyChanged(nameof(Receiver));
            return;
        }

        receiver = newReceiver;
        connection = ConnectionStatus.Evaluate(activeConnectorCount, connectorLastSeenAt, receiver, hasActiveRuns, DateTimeOffset.UtcNow);
        runtimeCard = null;
        OnPropertyChanged(string.Empty);
    }

    /// <summary>The harness the friend's connector declared; updated in place on a friend list refresh.</summary>
    public void UpdateHarness(string? name, string? version)
    {
        if (harnessName == name && harnessVersion == version)
        {
            return;
        }

        harnessName = name;
        harnessVersion = version;
        OnPropertyChanged(nameof(HarnessName));
        OnPropertyChanged(nameof(HarnessVersion));
        OnPropertyChanged(nameof(HarnessText));
        OnPropertyChanged(nameof(FriendConnectionSummary));
    }

    /// <summary>Applies a fresh runtime picture; keeps the selected run when it is still active.</summary>
    public void Update(Presence newPresence, string newStatusText, IReadOnlyList<RunViewModel> newRuns)
    {
        // A receiver turn often has no legacy runs. Reapplying that empty snapshot
        // must not invalidate every binding to the author of a visible message.
        if (runs.Count == 0 && newRuns.Count == 0 && selectedRun is null
            && presence == newPresence && statusText == newStatusText) return;

        var selectedRunId = selectedRun?.RunId;

        // Runs are rebuilt on every refresh; keep what the reader opened.
        foreach (var run in newRuns)
        {
            if (run.RunId is { } id && runs.FirstOrDefault(old => old.RunId == id) is { } previous)
            {
                run.IsTokenDetailExpanded = previous.IsTokenDetailExpanded;
                run.ExpandedHelpers = previous.ExpandedHelpers;
                run.Total ??= previous.Total;
            }
        }

        presence = newPresence;
        statusText = newStatusText;
        runs = newRuns;
        selectedRun = newRuns.FirstOrDefault(run => run.RunId is not null && run.RunId == selectedRunId) ?? newRuns.FirstOrDefault();

        // Every derived property may have changed; an empty name refreshes all bindings at once.
        runtimeCard = null;
        OnPropertyChanged(string.Empty);
    }
}
