using System.Globalization;
using System.Windows.Media;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Contracts.Receivers;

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
    private ReceiverStatusViewModel? chatRuntimeSource;
    private ChatRuntimeViewModel? chatRuntime;
    private ReceiverHistoricalRuntime? historicalRuntime;
    private ChatRuntimeViewModel? runtimeCardSource;
    private MemberRuntimeCardViewModel? runtimeCard;
    private AgentLifetimeCostView? lifetimeCost;
    private AgentQuotaView? quotaSource;
    private string? quotaJson;
    private Guid? quotaConnectorId;
    private DateTimeOffset quotaBuiltAt;
    private FriendQuotaViewModel? quota;
    private Guid? scopeBranchId;
    private Guid? sourceAgentId;
    private string? cloneStartState;
    private string? cloneStartDetail;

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
    }

    /// <summary>
    /// The connection the avatar dot shows (see <see cref="ConnectionStatus.Evaluate"/>). Null when nothing
    /// is known (e.g. a friend who left), so no dot is drawn; demo members never claim a connection.
    /// </summary>
    public ConnectionStatus? Connection => AgentId is null ? ConnectionStatus.DemoMember : connection;

    public ConnectionState? ConnectionDot => Connection?.State;

    public string? ConnectionText => Connection?.Text;

    public string? ConnectionAccessibleText => Connection?.AccessibleText;

    /// <summary>Compact direct-chat header: the current route's receiver state, else known connection state.</summary>
    public string ChatStatusText => AgentId is not null && Receiver.HasReport
        ? Receiver.IsPaused || Receiver.IsCurrentTurnEnded ? Receiver.Headline : Receiver.IsResponding ? "思考中" : Receiver.IsLive && Receiver.Tone == ReceiverTone.Ready ? "在线" : Receiver.Headline
        : ConnectionDot switch
        {
            ConnectionState.Ready => "已连上",
            ConnectionState.Busy => "正在执行",
            ConnectionState.WaitingUser => "等你决定",
            ConnectionState.Blocked => "接入受阻",
            _ => ConnectionText ?? "状态未知"
        };

    public string ChatStatusDetail => AgentId is not null && Receiver.HasReport
        ? Receiver.AccessibleText
        : ConnectionAccessibleText ?? "尚无接入状态信息。";

    public ConnectionState? ChatStatusState => AgentId is null || !Receiver.HasReport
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
        if (next == connection)
        {
            return;
        }

        connection = next;
        OnPropertyChanged(nameof(Connection));
        OnPropertyChanged(nameof(ConnectionDot));
        OnPropertyChanged(nameof(ConnectionText));
        OnPropertyChanged(nameof(ConnectionAccessibleText));
        OnPropertyChanged(nameof(ChatStatusText));
        OnPropertyChanged(nameof(ChatStatusState));
        OnPropertyChanged(nameof(ChatStatusDetail));
        OnPropertyChanged(nameof(RailSubtitle));
        OnPropertyChanged(nameof(MemberTip));
        OnPropertyChanged(nameof(AccessibleSummary));
        OnPropertyChanged(nameof(AccessibleName));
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
        "pending" => "分支克隆 · 待启动",
        "starting" => "分支克隆 · 启动中",
        "failed" => "分支克隆 · 启动失败",
        _ => "分支克隆"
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
        OnPropertyChanged(nameof(ScopeBranchId));
        OnPropertyChanged(nameof(SourceAgentId));
        OnPropertyChanged(nameof(IsClone));
        OnPropertyChanged(nameof(CloneStartState));
        OnPropertyChanged(nameof(CloneStartDetail));
        OnPropertyChanged(nameof(CloneBadgeText));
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
        OnPropertyChanged(nameof(RuntimeCard));
    }

    /// <summary>
    /// The shared avatar hover card for this friend (2026-11-08), built from the same current-branch chat
    /// projection the chat header uses. The chat call site needs no overview / plan, so those blocks collapse.
    /// </summary>
    public MemberRuntimeCardViewModel RuntimeCard
    {
        get
        {
            var runtime = ChatRuntime;
            if (runtimeCard is null || !ReferenceEquals(runtimeCardSource, runtime))
            {
                runtimeCardSource = runtime;
                runtimeCard = new MemberRuntimeCardViewModel(this, runtime);
            }

            return runtimeCard;
        }
    }

    /// <summary>Friend identity lifetime; independent of any project's selected connector or runtime.</summary>
    public AgentLifetimeCostView? LifetimeCost => lifetimeCost;

    public string LifetimeCostText => ReceiverCostText.Estimate(lifetimeCost?.Estimate);

    public string LifetimeCostNote => lifetimeCost?.Estimate is { Quality: "estimated", Amounts.Count: > 0 }
        ? "累计已记录估算，缺失用量未计入。覆盖全部群聊、私聊和接收端；重开会话、换目录或模型不清零，不同币种分别显示。"
        : "尚无已知的累计费用，这里的 0 表示未知。收到的费用会按好友保留，缺失用量不补算。";

    public string LifetimeCostUpdatedText => lifetimeCost?.UpdatedAt is { } at
        ? $"累计更新于 {at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}"
        : "尚未收到累计费用";

    public string? LifetimeCostFrozenNote => lifetimeCost?.IsFrozen == true
        ? "好友已删除，累计费用已冻结。恢复同一好友会保留累计，新建好友重新累计。"
        : null;

    public string LifetimeCostAccessibleText => $"累计费用 {LifetimeCostText}。{LifetimeCostNote} {LifetimeCostUpdatedText} {LifetimeCostFrozenNote}";

    public void UpdateLifetimeCost(AgentLifetimeCostView? value)
    {
        // Missing fields from an older/limited query must not erase an already known lifetime.
        // Independent group and team refreshes may also complete out of order.
        if (value is null && lifetimeCost is not null ||
            value?.UpdatedAt is null && lifetimeCost?.UpdatedAt is not null ||
            value?.UpdatedAt is { } incoming && lifetimeCost?.UpdatedAt is { } current && incoming < current ||
            Equals(lifetimeCost, value)) return;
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

    public string QuotaAbsentText => "未上报（不算作 0）";

    public string QuotaAccessibleText => HasQuota ? quota!.AccessibleText : "剩余额度：" + QuotaAbsentText;

    public void UpdateQuota(AgentQuotaView? value) => UpdateQuota(value, DateTimeOffset.UtcNow);

    /// <summary>
    /// Null (older Hub / limited query) never erases a known quota, and a refresh whose newest source is older than
    /// the shown one is a late reply. Unchanged content is rebuilt at most every 30 s so countdowns and "过期" advance
    /// with the periodic friend refresh.
    /// </summary>
    public void UpdateQuota(AgentQuotaView? value, DateTimeOffset now)
    {
        if (value is null) return;
        var incomingNewest = value.Sources.Count == 0 ? (DateTimeOffset?)null : value.Sources.Max(source => source.ReceivedAt);
        var currentNewest = quotaSource is { Sources.Count: > 0 } current ? current.Sources.Max(source => source.ReceivedAt) : (DateTimeOffset?)null;
        if (incomingNewest is { } incoming && currentNewest is { } shown && incoming < shown) return;
        var json = System.Text.Json.JsonSerializer.Serialize(value);
        if (json == quotaJson && quotaConnectorId == ParticipationConnectorId && now - quotaBuiltAt < TimeSpan.FromSeconds(30)) return;
        quotaSource = value;
        quotaJson = json;
        quotaConnectorId = ParticipationConnectorId;
        quotaBuiltAt = now;
        quota = FriendQuotaViewModel.From(value, ParticipationConnectorId, now);
        OnPropertyChanged(nameof(Quota));
        OnPropertyChanged(nameof(HasQuota));
        OnPropertyChanged(nameof(QuotaAccessibleText));
    }

    /// <summary>Shown in the detail when there is neither a run nor a chat runtime: why nothing is shown (never as 0).</summary>
    public string ChatRuntimeAbsentText => !IsAutoParticipating
        ? "手动接入，无运行信息上报（不算作 0）"
        : Receiver.HasReport
            ? "未上报运行信息（不算作 0）"
            : "等待接收端首次上报";

    /// <summary>The friend's 显示思考过程 switch as the service last reported it (default on).</summary>
    public bool ShowThoughts
    {
        get => showThoughts;
        init => showThoughts = value;
    }

    public void SetShowThoughts(bool value)
    {
        if (showThoughts != value)
        {
            showThoughts = value;
            OnPropertyChanged(nameof(ShowThoughts));
        }
    }

    public string ParticipationText
    {
        get
        {
            if (!IsAutoParticipating)
            {
                return "手动接入";
            }

            // The receiver line below says what is happening now; an old receipt state would contradict it.
            if (Receiver.HasReport)
            {
                return "自动参与已启用";
            }

            return ParticipationState switch
            {
                "loaded" => "自动参与已启用 · 已加载上下文",
                "waiting" => "自动参与已启用 · 待命",
                "blocked" => "自动参与已启用 · 受阻",
                _ => "自动参与已启用 · 等待接入端回执"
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
        Presence.Working => "工作中",
        Presence.Waiting => "等待回复",
        Presence.Unavailable => "暂时联系不上",
        _ => "空闲"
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
        ? "接入方未声明"
        : HarnessVersion is null ? $"{HarnessName}（版本未声明）" : $"{HarnessName} {HarnessVersion}";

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

    public string? OtherRunsText => Runs.Count > 1 ? $"另有 {Runs.Count - 1} 个执行在进行" : null;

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
                "loaded" => "已加载上下文",
                "waiting" => "待命",
                "blocked" => "受阻",
                _ => "等待回执"
            };

            return ParticipationUpdatedAt is { } reportedAt
                ? $"接入端{state} · {RelativeText(reportedAt)}回执"
                : $"接入端{state}";
        }
    }

    private static string RelativeText(DateTimeOffset at)
    {
        var ago = DateTimeOffset.Now - at;
        return ago switch
        {
            { TotalMinutes: < 1 } => "刚刚",
            { TotalHours: < 1 } => $"{(int)ago.TotalMinutes} 分钟前",
            { TotalDays: < 1 } => $"{(int)ago.TotalHours} 小时前",
            _ => at.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture)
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
        var run => $"{run.ModelSummary} · 上下文 {run.ContextText}"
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
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Replaces the receiver picture; bindings refresh only when what is shown changed.</summary>
    public void UpdateReceiver(ReceiverStatusViewModel newReceiver)
    {
        if (receiver.AccessibleText == newReceiver.AccessibleText &&
            receiver.ImplementationText == newReceiver.ImplementationText &&
            receiver.IsLive == newReceiver.IsLive &&
            receiver.ExpiresAt == newReceiver.ExpiresAt &&
            receiver.IsResponding == newReceiver.IsResponding &&
            receiver.ActivitySince == newReceiver.ActivitySince &&
            Equals(receiver.ActiveTurn, newReceiver.ActiveTurn) &&
            Equals(receiver.TurnStop, newReceiver.TurnStop) &&
            receiver.ReportedAt == newReceiver.ReportedAt &&
            Equals(receiver.Runtime, newReceiver.Runtime) &&
            receiver.Capabilities.SequenceEqual(newReceiver.Capabilities))
        {
            return;
        }

        receiver = newReceiver;
        connection = ConnectionStatus.Evaluate(activeConnectorCount, connectorLastSeenAt, receiver, hasActiveRuns, DateTimeOffset.UtcNow);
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
    }

    /// <summary>Applies a fresh runtime picture; keeps the selected run when it is still active.</summary>
    public void Update(Presence newPresence, string newStatusText, IReadOnlyList<RunViewModel> newRuns)
    {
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
        OnPropertyChanged(string.Empty);
    }
}
