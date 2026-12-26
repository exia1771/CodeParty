using System.Globalization;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>How a receiver line should look; never the only carrier of meaning (the text says it too).</summary>
public enum ReceiverTone
{
    Quiet,
    Ready,
    Active,
    Attention,
    Problem,
    Lost
}

/// <summary>One capability as reported by the receiver, in plain words.</summary>
public sealed record ReceiverCapabilityLine(string Label, string State, bool IsSupported)
{
    public string AccessibleText => $"{Label}：{State}";
}

/// <summary>
/// A friend's automatic receiver for this group (docs/contracts/acp-participation.md §6.1). Built
/// from the service's read-time status only: nothing here says "responding" unless the receiver
/// reported that it actually sent the turn to its Harness, and an expired report shows as lost.
/// </summary>
public sealed class ReceiverStatusViewModel
{
    private static readonly (string Key, string LabelKey)[] CapabilityLabels =
    [
        (ReceiverCapabilityKeys.Chat, "Member.0339"),
        (ReceiverCapabilityKeys.HubPublish, "Ui.0083"),
        (ReceiverCapabilityKeys.Resume, "Member.0398"),
        (ReceiverCapabilityKeys.Load, "Member.0399"),
        (ReceiverCapabilityKeys.Close, "Member.0400"),
        (ReceiverCapabilityKeys.Cancel, "Member.0401"),
        (ReceiverCapabilityKeys.MultiSession, "Member.0402"),
        (ReceiverCapabilityKeys.NativePermission, "Member.0403"),
        (ReceiverCapabilityKeys.StructuredQuestion, "Member.0404"),
        (ReceiverCapabilityKeys.RichContent, "Member.0405"),
        (ReceiverCapabilityKeys.WorkspaceSessions, "Member.0406"),
        (ReceiverCapabilityKeys.WorkspaceResources, "Member.0407"),
        (ReceiverCapabilityKeys.TurnControls, "Member.0408"),
        (ReceiverCapabilityKeys.ConversationBranches, "Member.0409"),
        (ReceiverCapabilityKeys.MemorySettings, "Member.MemorySettings")
    ];

    private readonly string headline;
    private readonly string? headlineKey;
    private readonly string? reason;
    private readonly string? reasonKey;

    private ReceiverStatusViewModel(string headline, ReceiverTone tone, string? headlineKey = null, string? reasonKey = null)
    {
        this.headline = headline;
        this.headlineKey = headlineKey;
        this.reasonKey = reasonKey;
        Tone = tone;
    }

    /// <summary>Main state in a few words, e.g. "待命" or "正在回应".</summary>
    public string Headline => headlineKey is not null ? Loc.T(headlineKey) : headline;

    public ReceiverTone Tone { get; }

    /// <summary>Plain-language reason and what to do, for blocked / waiting / lost states.</summary>
    public string? Reason
    {
        get => reasonKey is not null ? Loc.T(reasonKey) : reason;
        private init => reason = value;
    }

    /// <summary>Side note that does not replace the main state (unknown results, no public reply).</summary>
    public string? Note { get; private init; }

    /// <summary>When it last reported and how long that holds, e.g. "2 分钟前上报".</summary>
    public string? TimeText { get; private init; }

    /// <summary>Receiver, profile and Harness versions as reported; shown in the access details only.</summary>
    public string? ImplementationText { get; private init; }
    internal bool IsCodex { get; private init; }

    public IReadOnlyList<ReceiverCapabilityLine> Capabilities { get; private init; } = [];

    public bool HasCapabilities => Capabilities.Count > 0;

    /// <summary>True only while the service says the report holds; drives the re-read at expiry.</summary>
    public bool IsLive { get; private init; }

    /// <summary>The receiver declared conversation_branches (honest resume receipts, reads @branch transcripts).</summary>
    public bool SupportsConversationBranches { get; private init; }

    /// <summary>The receiver declared memory_settings (user-controlled local memory switches).</summary>
    public bool SupportsMemorySettings { get; private init; }

    public Guid? ReceiverInstanceId { get; private init; }

    /// <summary>Lease expiry from the service; re-read members when it passes before showing "lost".</summary>
    public DateTimeOffset? ExpiresAt { get; private init; }

    /// <summary>A real report exists (live, expired or stopped), as opposed to "not enabled" / "no information".</summary>
    public bool HasReport { get; private init; }

    /// <summary>The receiver said it stopped (or its session closed); not the same as an expired, lost report.</summary>
    public bool IsStopped { get; private init; }

    /// <summary>Live and actually sending a turn to its Harness (the only "responding" claim).</summary>
    public bool IsResponding { get; private init; }

    /// <summary>Live responding turn with a receiver-confirmed native work progress signal (E5).</summary>
    public bool IsProgressConfirmed => IsResponding && ActiveTurn?.NativeProgressAt is not null;

    /// <summary>Live with a turn running that its Harness keeps retrying: it cannot reach its own model service.</summary>
    public bool IsRetrying { get; private init; }

    /// <summary>When the current activity began (for responding: when the turn was sent to the Harness); receiver clock.</summary>
    public DateTimeOffset? ActivitySince { get; private init; }

    /// <summary>The route's latest chat-level runtime as the receiver reported it (acp-participation §15.1); null when never sent.</summary>
    public ReceiverRuntime? Runtime { get; private init; }
    internal string? SessionState { get; private init; }
    internal ReceiverWorkspaceReport? Workspace { get; private init; }
    public ReceiverActiveTurn? ActiveTurn { get; private init; }
    public bool IsCurrentTurnEnded { get; private init; }
    public bool IsPaused { get; private init; }
    public ReceiverTurnStopView? TurnStop { get; private init; }
    /// <summary>The receiver's latest real outcome; <see cref="ReceiverOutcome.At"/> is the turn's actual end.</summary>
    public ReceiverOutcome? LastOutcome { get; private init; }
    /// <summary>When a stopped receiver reported its stop; only meaningful with <see cref="IsStopped"/>.</summary>
    public DateTimeOffset? StoppedAt { get; private init; }
    public DateTimeOffset? ReportedAt { get; private init; }

    /// <summary>Live with work queued but not yet sent.</summary>
    public bool IsQueued { get; private init; }

    /// <summary>Live while its Harness session is still starting.</summary>
    public bool IsStarting { get; private init; }

    /// <summary>Live while waiting for the user's explicit confirmation/approval.</summary>
    public bool IsWaitingUser { get; private init; }

    /// <summary>Short line for the member row, e.g. "自动接收 · 待命".</summary>
    public string ShortLine => Loc.F("Member.0410", Headline);

    public string AccessibleText => string.Join("，", new[] { ShortLine, Reason, Note, TimeText }.Where(part => !string.IsNullOrEmpty(part)));

    public static ReceiverStatusViewModel NotEnabled { get; } = new(string.Empty, ReceiverTone.Quiet, headlineKey: "Branch.0070", reasonKey: "Member.0411");

    public static ReceiverStatusViewModel NoInformation { get; } = new(string.Empty, ReceiverTone.Quiet, headlineKey: "Member.0412", reasonKey: "Member.0413");

    /// <summary>Maps the service view; <paramref name="selected"/> is whether the member has a participation connector.</summary>
    public static ReceiverStatusViewModel From(ReceiverStatusView? view, bool selected, DateTimeOffset now)
    {
        if (!selected)
        {
            return NotEnabled;
        }

        if (view is null)
        {
            return NoInformation;
        }

        var (headline, tone, reason) = MainState(view);
        return new ReceiverStatusViewModel(headline, tone)
        {
            Reason = reason,
            Note = NoteOf(view),
            TimeText = TimeOf(view, now),
            ImplementationText = ImplementationOf(view.Receiver),
            IsCodex = view.Receiver?.ProfileId == "codex-app-server",
            Capabilities = CapabilitiesOf(view.Capabilities),
            IsLive = view.Status == ReceiverStatuses.Live,
            SupportsConversationBranches = view.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.ConversationBranches)?.State == ReceiverCapabilityStates.Supported,
            SupportsMemorySettings = view.Capabilities?.GetValueOrDefault(ReceiverCapabilityKeys.MemorySettings)?.State == ReceiverCapabilityStates.Supported,
            ReceiverInstanceId = view.ReceiverInstanceId,
            ExpiresAt = view.ExpiresAt,
            HasReport = true,
            IsStopped = view.Status == ReceiverStatuses.Stopped || view.Session == ReceiverSessionStates.Closed,
            IsResponding = !ReceiverTurnFacts.IsPauseCurrent(view) && !ReceiverTurnFacts.IsConfirmedEnded(view) && tone == ReceiverTone.Active && view.Activity == ReceiverActivities.Responding,
            IsRetrying = !ReceiverTurnFacts.IsPauseCurrent(view) && !ReceiverTurnFacts.IsConfirmedEnded(view) && tone == ReceiverTone.Attention && IsUpstreamRetry(view),
            ActivitySince = view.ActivitySince,
            Runtime = view.Runtime,
            SessionState = view.Session,
            Workspace = view.Workspace,
            ActiveTurn = view.ActiveTurn,
            IsCurrentTurnEnded = ReceiverTurnFacts.IsConfirmedEnded(view),
            IsPaused = ReceiverTurnFacts.IsPauseCurrent(view),
            TurnStop = view.TurnStop,
            LastOutcome = view.LastOutcome,
            StoppedAt = view.StoppedAt,
            ReportedAt = view.ReportedAt,
            IsQueued = tone == ReceiverTone.Active && view.Activity == ReceiverActivities.Queued,
            IsStarting = tone == ReceiverTone.Active && view.Session == ReceiverSessionStates.Starting,
            IsWaitingUser = !ReceiverTurnFacts.IsPauseCurrent(view) && !ReceiverTurnFacts.IsConfirmedEnded(view)
                && view.Activity == ReceiverActivities.WaitingUser
        };
    }

    private static (string Headline, ReceiverTone Tone, string? Reason) MainState(ReceiverStatusView view)
    {
        if (view.Status == ReceiverStatuses.Stopped || view.Session == ReceiverSessionStates.Closed)
        {
            return (Loc.T("Chat.0083"), ReceiverTone.Quiet, Loc.T("Member.0414"));
        }

        if (view.Status == ReceiverStatuses.Expired)
        {
            return (Loc.T("Member.0212"), ReceiverTone.Lost, Loc.T("Member.0415"));
        }

        if (ReceiverTurnFacts.IsPauseCurrent(view)) return (Loc.T("Member.0063"), ReceiverTone.Ready, null);
        if (ReceiverTurnFacts.IsConfirmedEnded(view))
            return (view.TurnStop!.ResumeMessageId is not null ? Loc.T("Member.0327") : Loc.T("Branch.0004"), ReceiverTone.Ready, null);

        if (view.Activity == ReceiverActivities.WaitingUser)
        {
            var count = view.WaitingInteractionIds?.Count ?? 0;
            return (Loc.T("Member.0059"), ReceiverTone.Attention,
                count > 1 ? Loc.F("Member.0416", count) : Loc.T("Member.0417"));
        }

        if (view.Error?.Code == ReceiverErrorCodes.ChainLimitReached)
        {
            return (Loc.T("Member.0059"), ReceiverTone.Attention, ErrorText(ReceiverErrorCodes.ChainLimitReached));
        }

        // Not blocked: the turn is still running and the Harness retries it by itself.
        if (IsUpstreamRetry(view))
        {
            return (Loc.T("Conn.0077"), ReceiverTone.Attention, ErrorText(ReceiverErrorCodes.AgentUpstreamUnavailable));
        }

        if (view.Error is { } error)
        {
            return (error.Code == BranchSessionView.ModelUnavailableErrorCode ? Loc.T("Member.0418") : Loc.T("Branch.0008"),
                ReceiverTone.Problem, ErrorText(error.Code));
        }

        if (view.Activity == ReceiverActivities.Blocked ||
            view.Session is ReceiverSessionStates.NeedsAuth or ReceiverSessionStates.NeedsNewSession or ReceiverSessionStates.Failed)
        {
            return (Loc.T("Branch.0008"), ReceiverTone.Problem, view.Session switch
            {
                ReceiverSessionStates.NeedsAuth => ErrorText(ReceiverErrorCodes.AuthRequired),
                ReceiverSessionStates.NeedsNewSession => ErrorText(ReceiverErrorCodes.SessionResumeUnsupported),
                _ => Loc.T("Member.0419")
            });
        }

        return view.Activity switch
        {
            BranchReceiverProjection.UnknownActivity => (Loc.T("Branch.0009"), ReceiverTone.Quiet, Loc.T("Member.0420")),
            ReceiverActivities.Responding => view.ActiveTurn?.NativeProgressAt is not null
                ? (Loc.T("Usage.0033"), ReceiverTone.Active, null)
                : (Loc.T("Member.TurnProcessingUnconfirmed"), ReceiverTone.Active, Loc.T("Member.TurnProcessingUnconfirmedDetail")),
            ReceiverActivities.Queued => (Loc.T("Branch.0006"), ReceiverTone.Active, QueueText(view.Queue)),
            _ when view.Session == ReceiverSessionStates.Starting => (Loc.T("Member.0421"), ReceiverTone.Active, null),
            _ => (Loc.T("Member.0327"), ReceiverTone.Ready, null)
        };
    }

    private static bool IsUpstreamRetry(ReceiverStatusView view) =>
        view.Activity == ReceiverActivities.Responding && view.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable;

    private static string? QueueText(ReceiverQueueCounts? queue) =>
        queue is { Queued: > 0 } ? Loc.F("Member.0422", queue.Queued) : null;

    private static string? NoteOf(ReceiverStatusView view)
    {
        if (view.Status != ReceiverStatuses.Live)
        {
            return null;
        }

        if (view.Queue is { Unknown: > 0 } || view.LastOutcome?.Outcome == ReceiverOutcomes.Unknown)
        {
            return Loc.T("Member.0423");
        }

        return view.LastOutcome?.Outcome == ReceiverOutcomes.NoPublicReply ? Loc.T("Member.0424") : null;
    }

    private static string? TimeOf(ReceiverStatusView view, DateTimeOffset now)
    {
        if (view.Status == ReceiverStatuses.Stopped && view.StoppedAt is { } stoppedAt)
        {
            return Loc.F("Member.0425", Relative(stoppedAt, now));
        }

        return view.ReportedAt is { } reportedAt ? Loc.F("Member.0426", Relative(reportedAt, now)) : null;
    }

    private static string? ImplementationOf(ReceiverIdentity? identity)
    {
        if (identity is null)
        {
            return null;
        }

        var parts = new List<string> { $"{identity.Implementation} {identity.ImplementationVersion}" };
        parts.Add(identity.ProfileId is null ? Loc.F("Member.0427", identity.ProfileVersion) : Loc.F("Member.0428", identity.ProfileId, identity.ProfileVersion));
        parts.Add(identity.AgentName is null && identity.AgentVersion is null
            ? Loc.T("Member.0429")
            : $"Harness {identity.AgentName ?? Loc.T("Member.0430")} {identity.AgentVersion ?? Loc.T("Member.0431")}");
        parts.Add(identity.ProtocolVersion is null ? Loc.T("Member.0432") : Loc.F("Member.0433", identity.ProtocolVersion));
        return string.Join(" · ", parts);
    }

    private static IReadOnlyList<ReceiverCapabilityLine> CapabilitiesOf(IReadOnlyDictionary<string, ReceiverCapability>? capabilities)
    {
        if (capabilities is null)
        {
            return [];
        }

        // Missing keys are unverified by contract; list every known capability so nothing reads as supported by omission.
        return CapabilityLabels
            .Select(item =>
            {
                var capability = capabilities.GetValueOrDefault(item.Key);
                var state = capability?.State ?? ReceiverCapabilityStates.Unverified;
                return new ReceiverCapabilityLine(Loc.T(item.LabelKey), StateText(state, capability?.Reason), state == ReceiverCapabilityStates.Supported);
            })
            .ToList();
    }

    private static string StateText(string state, string? reason)
    {
        var text = state switch
        {
            ReceiverCapabilityStates.Supported => Loc.T("Member.0434"),
            ReceiverCapabilityStates.Limited => Loc.T("Member.0435"),
            ReceiverCapabilityStates.Unsupported => Loc.T("Member.0382"),
            _ => Loc.T("Member.0436")
        };

        var why = reason switch
        {
            ReceiverCapabilityReasons.NotDeclared => Loc.T("Member.0437"),
            ReceiverCapabilityReasons.VersionUnsupported => Loc.T("Member.0438"),
            ReceiverCapabilityReasons.NotImplemented => Loc.T("Member.0439"),
            ReceiverCapabilityReasons.PolicyDisabled => Loc.T("Member.0440"),
            ReceiverCapabilityReasons.FailedCheck => Loc.T("Member.0441"),
            ReceiverCapabilityReasons.Untested => Loc.T("Member.0442"),
            _ => null
        };

        return why is null ? text : $"{text}（{why}）";
    }

    /// <summary>Fixed receiver error codes in plain words with the next step; never raw protocol text.</summary>
    internal static string ErrorText(string code) => code switch
    {
        BranchSessionView.ModelUnavailableErrorCode => Loc.T("Member.0443"),
        ReceiverErrorCodes.HubUnauthenticated => Loc.T("Member.0444"),
        ReceiverErrorCodes.HubForbidden => Loc.T("Member.0445"),
        ReceiverErrorCodes.AgentStartFailed => Loc.T("Member.0446"),
        ReceiverErrorCodes.AgentExited => Loc.T("Member.0447"),
        ReceiverErrorCodes.ProtocolViolation => Loc.T("Member.0448"),
        ReceiverErrorCodes.ProtocolVersionMismatch => Loc.T("Member.0449"),
        ReceiverErrorCodes.AuthRequired => Loc.T("Member.0450"),
        ReceiverErrorCodes.CapabilityMissing => Loc.T("Member.0451"),
        ReceiverErrorCodes.SessionResumeUnsupported => Loc.T("Member.0452"),
        ReceiverErrorCodes.PromptTimeout => Loc.T("Member.0453"),
        ReceiverErrorCodes.NativeRequestTimeout => Loc.T("Member.0454"),
        ReceiverErrorCodes.QueueFull => Loc.T("Member.0455"),
        ReceiverErrorCodes.ChainLimitReached => Loc.T("Member.0456"),
        ReceiverErrorCodes.PublishUnsupported => Loc.T("Member.0457"),
        ReceiverErrorCodes.AgentUpstreamUnavailable => Loc.T("Member.0458"),
        _ => Loc.T("Member.0459")
    };

    private static string Relative(DateTimeOffset at, DateTimeOffset now)
    {
        var ago = now - at;
        return ago switch
        {
            { TotalMinutes: < 1 } => Loc.T("Member.0331"),
            { TotalHours: < 1 } => Loc.F("Member.0332", (int)ago.TotalMinutes),
            { TotalDays: < 1 } => Loc.F("Member.0333", (int)ago.TotalHours),
            _ => at.ToLocalTime().ToString(Loc.T("Usage.0048"), CultureInfo.InvariantCulture) + " "
        };
    }
}
