using System.Windows.Media;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Shared-contract DTOs to view models. Values pass through unchanged: missing telemetry stays
/// unknown, nothing is summed, and presence is derived only from reported runs (there is no
/// online signal in the contract, so the UI never claims one).
/// </summary>
public static class ContractMapping
{
    private static string ReporterSource => Loc.T("Ui.0042");

    private static readonly Color[][] MemberColors =
    [
        [Hex("#5ED6C0"), Hex("#6FA8F5")],
        [Hex("#FFB38A"), Hex("#F58FB0")],
        [Hex("#B9A5F5"), Hex("#7FC4F7")],
        [Hex("#F7D774"), Hex("#8BDDB4")],
        [Hex("#FF9E8A"), Hex("#FFC56E")],
        [Hex("#8FD3F4"), Hex("#A6A1F5")]
    ];

    private static readonly Color[][] GroupPalettes =
    [
        [Hex("#7BE0CF"), Hex("#8DB8F7"), Hex("#FFC4A3")],
        [Hex("#C3B1F7"), Hex("#FFB7A6"), Hex("#9EDFF2")],
        [Hex("#FFD27A"), Hex("#7FD8C2"), Hex("#F7A8C8")],
        [Hex("#9CC9FF"), Hex("#B8F0C8"), Hex("#FFC9A8")]
    ];

    /// <summary>A stable, pleasant palette per id so a group or member keeps its colors.</summary>
    public static IReadOnlyList<Color> GroupPalette(Guid projectId) => GroupPalettes[Bucket(projectId, GroupPalettes.Length)];

    internal static IReadOnlyList<Color> MemberPalette(Guid agentId) => MemberColors[Bucket(agentId, MemberColors.Length)];

    public static MemberViewModel ToMember(MemberView member, IReadOnlyList<RunViewModel> runs, AvatarStore? avatars = null)
    {
        var colors = MemberPalette(member.AgentId);
        var (presence, status) = PresenceOf(runs);
        var mapped = new MemberViewModel(member.Name, RoleLabel(member.Role, member.RoleDisplayName), colors[0], colors[1], presence, status, runs)
        {
            AgentId = member.AgentId,
            Version = member.Version,
            RoleKey = member.Role,
            MembershipId = member.MembershipId == Guid.Empty ? null : member.MembershipId,
            ParticipationConnectorId = member.ParticipationConnectorId,
            ParticipationState = member.ParticipationState,
            ParticipationContextVersion = member.ParticipationContextVersion,
            ParticipationUpdatedAt = member.ParticipationUpdatedAt,
            Receiver = ToReceiver(member),
            HistoricalRuntime = member.HistoricalRuntime,
            Responsibilities = member.Responsibilities,
            PermissionKeys = member.Permissions.ToList(),
            ShowThoughts = member.ShowThoughts,
            ScopeBranchId = member.ScopeBranchId,
            SourceAgentId = member.SourceAgentId,
            CloneStartState = member.CloneStartState,
            CloneStartDetail = member.CloneStartDetail
        };
        mapped.SetAvatar(member.AvatarRef, avatars);
        mapped.UpdateLifetimeCost(member.LifetimeCost);
        mapped.UpdateQuota(member.Quota);
        ApplyConnection(mapped, member, runs);
        return mapped;
    }

    /// <summary>Connection inputs of a group member; its runs in this group say whether it is executing.</summary>
    public static void ApplyConnection(MemberViewModel target, MemberView member, IReadOnlyList<RunViewModel> runs) =>
        target.UpdateConnection(member.ActiveConnectorCount, member.ConnectorLastSeenAt, member.ActiveRunCount > 0 || runs.Count > 0);

    /// <summary>The member's receiver as the service reported it at read time (acp-participation §6.1).</summary>
    public static ReceiverStatusViewModel ToReceiver(MemberView member) =>
        ReceiverStatusViewModel.From(member.Receiver, member.ParticipationConnectorId is not null, DateTimeOffset.UtcNow);

    /// <summary>
    /// A team agent as a friend (no runtime yet; the open group supplies live runs for its members).
    /// The harness comes from the friend's connector, as that connector declared it.
    /// </summary>
    public static MemberViewModel ToFriend(Contracts.Admin.AgentAdminView agent, Contracts.Admin.ConnectorView? connector = null, AvatarStore? avatars = null)
    {
        var colors = MemberPalette(agent.AgentId);
        var friend = new MemberViewModel(agent.Name, RoleLabel(agent.Role, agent.RoleDisplayName), colors[0], colors[1], Presence.Idle, string.Empty, [])
        {
            AgentId = agent.AgentId,
            Version = agent.Version,
            RoleKey = agent.Role,
            Responsibilities = agent.Responsibilities,
            PermissionKeys = agent.Permissions.ToList(),
            HarnessName = connector?.HarnessName,
            HarnessVersion = connector?.HarnessName is null ? null : connector.HarnessVersion,
            ShowThoughts = agent.ShowThoughts,
            DefaultConnectorId = agent.DefaultConnectorId
        };
        friend.SetAvatar(agent.AvatarRef, avatars);
        friend.UpdateLifetimeCost(agent.LifetimeCost);
        friend.UpdateQuota(agent.Quota);
        ApplyFriendConnection(friend, agent);
        return friend;
    }

    /// <summary>
    /// Updates a team friend in place from a fresh read, so the list keeps its items, selection and focus.
    /// Runs are not part of the team read, so whether it is executing stays unknown here.
    /// </summary>
    public static void UpdateFriend(MemberViewModel friend, Contracts.Admin.AgentAdminView agent, Contracts.Admin.ConnectorView? connector, AvatarStore? avatars)
    {
        friend.UpdateProfile(
            agent.Name,
            RoleLabel(agent.Role, agent.RoleDisplayName),
            agent.Role,
            agent.Responsibilities,
            agent.Permissions.ToList(),
            agent.Version);
        friend.UpdateHarness(connector?.HarnessName, connector?.HarnessName is null ? null : connector.HarnessVersion);
        friend.SetShowThoughts(agent.ShowThoughts);
        friend.SetDefaultConnectorId(agent.DefaultConnectorId);
        friend.SetAvatar(agent.AvatarRef, avatars);
        friend.UpdateLifetimeCost(agent.LifetimeCost);
        friend.UpdateQuota(agent.Quota);
        ApplyFriendConnection(friend, agent);
    }

    private static void ApplyFriendConnection(MemberViewModel friend, Contracts.Admin.AgentAdminView agent) =>
        friend.UpdateConnection(agent.ActiveConnectorCount, agent.ConnectorLastSeenAt, activeRuns: null);

    /// <summary>Busy when reporting runs exist; unreachable when the reporter went silent. Never "online".</summary>
    public static (Presence Presence, string Status) PresenceOf(IReadOnlyList<RunViewModel> runs)
    {
        if (runs.FirstOrDefault() is not { } primary)
        {
            return (Presence.Idle, string.Empty);
        }

        if (runs.Any(run => run.IsUnavailable))
        {
            return (Presence.Unavailable, Loc.F("Ui.0043", primary.UpdatedText));
        }

        // Presence follows what was reported: a run that reports idle / done is not shown as working.
        var presence = primary.Snapshot.Activity.State switch
        {
            ActivityState.Waiting or ActivityState.Blocked => Presence.Waiting,
            ActivityState.Idle or ActivityState.Completed or ActivityState.Failed or ActivityState.Interrupted => Presence.Idle,
            _ => Presence.Working
        };
        var status = primary.ActivitySummary is { } summary ? $"{primary.ActivityText} · {summary}" : $"{primary.ActivityText} · {primary.TaskTitle}";
        return (presence, status);
    }

    public static RunViewModel ToRun(RunTreeView run, string taskTitle)
    {
        var root = run.Root;
        var snapshot = Snapshot(root?.Latest, root?.Freshness, root?.ChildrenVisibility, root?.ReceivedAt ?? run.StartedAt, run.ExecutionState);
        var helpers = root?.Children.Select(ToHelper).ToList() ?? [];
        return new RunViewModel(taskTitle, snapshot, helpers) { RunId = run.RunId, TaskId = run.TaskId, ExecutionState = run.ExecutionState };
    }

    private static SubAgentViewModel ToHelper(TelemetryNodeView node) =>
        new(node.Label, Snapshot(node.Latest, node.Freshness, node.ChildrenVisibility, node.ReceivedAt, executionState: null),
            node.Children.Select(ToHelper).ToList())
        {
            SpanId = node.SpanId,
            IsOverLimit = node.OverLimit
        };

    private static RuntimeSnapshot Snapshot(
        RuntimeReport? latest,
        string? freshness,
        string? childrenVisibility,
        DateTimeOffset? receivedAt,
        string? executionState)
    {
        var stale = freshness is "stale" or "unavailable";
        var unavailable = freshness == "unavailable" || executionState == "unknown";
        if (latest is not null)
        {
            return new RuntimeSnapshot
            {
                Model = latest.Model,
                ConfiguredModelName = latest.Model.Basis == ModelBasis.Configured ? latest.Model.DisplayName ?? latest.Model.Id : null,
                Reasoning = latest.Reasoning,
                Activity = latest.Activity,
                Context = latest.Context,
                Usage = latest.Usage,
                Cost = latest.Cost,
                ChildrenVisibility = latest.ChildrenVisibility,
                ObservedAt = latest.ObservedAt,
                IsStale = stale,
                IsUnavailable = unavailable,
                Source = ReporterSource
            };
        }

        // The run exists but nothing has been reported yet: every value is unknown, not zero.
        var unknown = new CounterValue { Quality = MetricQuality.Unknown };
        return new RuntimeSnapshot
        {
            Model = new RuntimeModel { Basis = ModelBasis.Unknown },
            Reasoning = new RuntimeReasoning { Basis = ReasoningBasis.Unknown },
            Activity = new RuntimeActivity { State = ActivityFromExecution(executionState), Summary = Loc.T("Ui.0044") },
            Context = new RuntimeContext
            {
                UsedTokens = unknown,
                WindowTokens = new WindowValue { Quality = MetricQuality.Unknown },
                Basis = ContextBasis.Unknown
            },
            Usage = new RuntimeUsage
            {
                Coverage = UsageCoverage.Self,
                InputTokens = unknown,
                OutputTokens = unknown,
                CachedInputTokens = unknown,
                ReasoningOutputTokens = unknown
            },
            Cost = new RuntimeCost { Quality = MetricQuality.Unknown, Coverage = UsageCoverage.Self },
            ChildrenVisibility = childrenVisibility switch
            {
                "complete" => ChildrenVisibility.Complete,
                "partial" => ChildrenVisibility.Partial,
                _ => ChildrenVisibility.Unknown
            },
            ObservedAt = receivedAt,
            IsStale = stale,
            IsUnavailable = unavailable,
            Source = ReporterSource
        };
    }

    private static ActivityState ActivityFromExecution(string? executionState) => executionState switch
    {
        "accepted" => ActivityState.Planning,
        "running" or "cancel_requested" => ActivityState.Working,
        _ => ActivityState.Unknown
    };

    /// <summary>
    /// Keeps the exact stored Markdown body. Formatting belongs to the desktop renderer.
    /// </summary>
    public static MessageItemViewModel ToMessage(MessageView message, Func<Guid, MemberViewModel?> findMember, AttachmentFiles? attachments = null)
    {
        var author = message.AuthorAgentId is { } agentId
            ? findMember(agentId) ?? Stranger(agentId, message.AuthorName)
            : null;
        return new MessageItemViewModel(author, message.Body, message.CreatedAt)
        {
            MessageId = message.MessageId,
            AuthorConnectorName = message.AuthorConnectorName,
            ParentMessageId = message.ParentMessageId,
            ReplyToMessageId = message.ReplyToMessageId,
            MentionIds = message.Mentions ?? [],
            // Only top-level messages open a thread; inside one, replies are answered in the thread panel.
            SupportsReply = message.ParentMessageId is null,
            Attachments = message.Attachments.Count == 0
                ? []
                : message.Attachments
                    .Select(attachment => new MessageAttachmentViewModel(
                        attachment.Kind,
                        attachment.Name,
                        attachment.MediaType,
                        attachment.ByteSize,
                        attachment.Width,
                        attachment.Height,
                        attachments?.Resolve(attachment.StorageRef),
                        attachments))
                    .ToList()
        };
    }

    private static MemberViewModel Stranger(Guid agentId, string? name)
    {
        var colors = MemberPalette(agentId);
        return new MemberViewModel(string.IsNullOrWhiteSpace(name) ? Loc.T("Ui.0045") : name, Loc.T("Ui.0046"), colors[0], colors[1], Presence.Idle, string.Empty, [])
        {
            AgentId = agentId
        };
    }

    public static (string StateText, TaskTone Tone, string NextStep) TaskState(TaskSummaryView task)
    {
        var owner = task.OwnerName ?? Loc.T("Ui.0046");
        return task.State switch
        {
            "pending" => (Loc.T("Ui.0047"), TaskTone.Active, task.BlockingReason ?? Loc.T("Ui.0048")),
            "ready" when task.CurrentArtifactId is not null => (Loc.T("Ui.0049"), TaskTone.Review, Loc.T("Ui.0050")),
            "ready" => (Loc.T("Ui.0051"), TaskTone.Active, task.BlockingReason ?? Loc.T("Ui.0052")),
            "running" => (Loc.T("Ui.0053"), TaskTone.Active, task.BlockingReason ?? Loc.F("Ui.0054", owner)),
            "waiting" => (Loc.T("Ui.0055"), TaskTone.Active, task.BlockingReason ?? Loc.T("Ui.0056")),
            "in_review" => (Loc.T("Ui.0057"), TaskTone.Review, Loc.T("Ui.0058")),
            "blocked" => (Loc.T("Ui.0059"), TaskTone.Blocked, task.BlockingReason ?? Loc.T("Ui.0060")),
            "failed" => (Loc.T("Ui.0061"), TaskTone.Blocked, task.BlockingReason ?? Loc.T("Ui.0062")),
            "completed" => (Loc.T("Ui.0063"), TaskTone.Done, Loc.T("Ui.0063")),
            "canceled" => (Loc.T("Ui.0064"), TaskTone.Cancelled, Loc.T("Ui.0064")),
            _ => (task.State, TaskTone.Active, task.BlockingReason ?? string.Empty)
        };
    }

    /// <summary>Fills an expanded task card from the task detail.</summary>
    public static void ApplyDetail(TaskCardViewModel card, TaskDetailView detail, Func<Guid, MemberViewModel?> findMember)
    {
        card.Goal = string.IsNullOrWhiteSpace(detail.Description) ? Loc.T("Ui.0065") : detail.Description;
        card.Acceptance = detail.Acceptance.Select(criterion => criterion.Text).ToList();

        // Exact current artifact only; an older one never stands in for it.
        var artifact = detail.Artifacts.FirstOrDefault(item => item.ArtifactId == detail.Task.CurrentArtifactId);
        card.ArtifactText = artifact is not null
            ? Loc.F("Ui.0066", Short(artifact.RevisionDigest), artifact.Location)
            : detail.Task.CurrentArtifactId is not null ? Loc.T("Ui.0067") : Loc.T("Ui.0068");
        card.ReportSummary = artifact is null ? null
            : artifact.Summary is { Length: > 0 } summary ? summary : Loc.T("Ui.0069");
        card.OpenItems = artifact?.OpenItems ?? [];
        card.ReviewText = detail.Reviews.OrderByDescending(review => review.CreatedAt).FirstOrDefault() is { } review
            ? Loc.F("Ui.0071", findMember(review.ReviewerAgentId)?.Name ?? Loc.T("Ui.0046"), (review.SelfReview ? Loc.T("Ui.0070") : string.Empty), VerdictLabel(review), review.Findings.Count)
            : Loc.T("Ui.0072");
        card.ApprovalText = ApprovalText(detail.ExecutionApprovals, id => findMember(id)?.Name ?? Loc.T("Ui.0045"));
    }

    /// <summary>The latest execution go-ahead in words; null when the legacy task never needed one.</summary>
    public static string? ApprovalText(IReadOnlyList<ExecutionApprovalView> approvals, Func<Guid, string> nameOf)
    {
        if (approvals.OrderByDescending(approval => approval.CreatedAt).FirstOrDefault() is not { } latest)
        {
            return null;
        }

        var executor = latest.ExecutorName ?? nameOf(latest.ExecutorAgentId);
        return latest.State switch
        {
            ExecutionApprovalStates.Pending => Loc.F("Ui.0073", executor),
            ExecutionApprovalStates.Approved when latest.Source == ExecutionApprovalSources.Proposal => Loc.F("Ui.0074", executor),
            ExecutionApprovalStates.Approved => Loc.F("Ui.0075", executor),
            ExecutionApprovalStates.Rejected => Loc.F("Ui.0076", executor),
            ExecutionApprovalStates.Withdrawn => Loc.F("Ui.0077", executor),
            _ => Loc.T("Ui.0078")
        };
    }

    private static string VerdictLabel(ReviewView review) => review.State switch
    {
        "approved" => Loc.T("Ui.0079"),
        "changes_requested" => Loc.T("Ui.0080"),
        "pending" => Loc.T("Ui.0081"),
        "superseded" => Loc.T("Ui.0082"),
        var state => state
    };

    public static string PermissionLabel(string permission) => permission switch
    {
        "messages.send" => Loc.T("Ui.0083"),
        "runs.execute" => Loc.T("Ui.0084"),
        "tasks.create" => Loc.T("Ui.0085"),
        "tasks.delegate" => Loc.T("Ui.0086"),
        "tasks.finalize" => Loc.T("Ui.0087"),
        "tasks.control" => Loc.T("Ui.0088"),
        "reviews.submit" => Loc.T("Ui.0089"),
        _ => permission
    };

    /// <summary>
    /// A role's name for the friend profile and forms: the team role's current display name from the
    /// service; 无 for the empty key; otherwise 未知角色 (never the raw key).
    /// </summary>
    public static string RoleLabel(string role, string? displayName)
    {
        if (displayName is { Length: > 0 })
        {
            return displayName;
        }

        return role.Length == 0 ? Loc.T("Ui.0090") : Loc.T("Ui.0091");
    }

    private static string Short(string digest) => digest.Length > 7 ? digest[..7] : digest;

    private static int Bucket(Guid id, int count) => (int)((uint)id.GetHashCode() % (uint)count);

    private static Color Hex(string value) => (Color)ColorConverter.ConvertFromString(value);
}
