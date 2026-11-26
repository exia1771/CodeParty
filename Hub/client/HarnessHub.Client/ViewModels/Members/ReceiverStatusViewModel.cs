using System.Globalization;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Data;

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
    private static readonly (string Key, string Label)[] CapabilityLabels =
    [
        (ReceiverCapabilityKeys.Chat, "聊天"),
        (ReceiverCapabilityKeys.HubPublish, "在群里发言"),
        (ReceiverCapabilityKeys.Resume, "重启后接着聊"),
        (ReceiverCapabilityKeys.Load, "重启后带历史恢复"),
        (ReceiverCapabilityKeys.Close, "单独关闭会话"),
        (ReceiverCapabilityKeys.Cancel, "取消正在进行的回应"),
        (ReceiverCapabilityKeys.MultiSession, "同时进行多个会话"),
        (ReceiverCapabilityKeys.NativePermission, "原生工具批准卡片"),
        (ReceiverCapabilityKeys.StructuredQuestion, "原生提问卡片"),
        (ReceiverCapabilityKeys.RichContent, "图片等非文字材料"),
        (ReceiverCapabilityKeys.WorkspaceSessions, "工作区与新开会话"),
        (ReceiverCapabilityKeys.WorkspaceResources, "接入端文件只读浏览"),
        (ReceiverCapabilityKeys.TurnControls, "停止当前思考"),
        (ReceiverCapabilityKeys.ConversationBranches, "会话分支（恢复各分支原会话、读取引用的分支）")
    ];

    private ReceiverStatusViewModel(string headline, ReceiverTone tone)
    {
        Headline = headline;
        Tone = tone;
    }

    /// <summary>Main state in a few words, e.g. "待命" or "正在回应".</summary>
    public string Headline { get; }

    public ReceiverTone Tone { get; }

    /// <summary>Plain-language reason and what to do, for blocked / waiting / lost states.</summary>
    public string? Reason { get; private init; }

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

    /// <summary>Lease expiry from the service; re-read members when it passes before showing "lost".</summary>
    public DateTimeOffset? ExpiresAt { get; private init; }

    /// <summary>A real report exists (live, expired or stopped), as opposed to "not enabled" / "no information".</summary>
    public bool HasReport { get; private init; }

    /// <summary>The receiver said it stopped (or its session closed); not the same as an expired, lost report.</summary>
    public bool IsStopped { get; private init; }

    /// <summary>Live and actually sending a turn to its Harness (the only "responding" claim).</summary>
    public bool IsResponding { get; private init; }

    /// <summary>Live with a turn running that its Harness keeps retrying: it cannot reach its own model service.</summary>
    public bool IsRetrying { get; private init; }

    /// <summary>When the current activity began (for responding: when the turn was sent to the Harness); receiver clock.</summary>
    public DateTimeOffset? ActivitySince { get; private init; }

    /// <summary>The route's latest chat-level runtime as the receiver reported it (acp-participation §15.1); null when never sent.</summary>
    public ReceiverRuntime? Runtime { get; private init; }
    public ReceiverActiveTurn? ActiveTurn { get; private init; }
    public bool IsCurrentTurnEnded { get; private init; }
    public bool IsPaused { get; private init; }
    public ReceiverTurnStopView? TurnStop { get; private init; }
    public DateTimeOffset? ReportedAt { get; private init; }

    /// <summary>Live with work queued but not yet sent.</summary>
    public bool IsQueued { get; private init; }

    /// <summary>Live while its Harness session is still starting.</summary>
    public bool IsStarting { get; private init; }

    /// <summary>Short line for the member row, e.g. "自动接收 · 待命".</summary>
    public string ShortLine => $"自动接收 · {Headline}";

    public string AccessibleText => string.Join("，", new[] { ShortLine, Reason, Note, TimeText }.Where(part => !string.IsNullOrEmpty(part)));

    public static ReceiverStatusViewModel NotEnabled { get; } = new("未开启", ReceiverTone.Quiet)
    {
        Reason = "这位好友在本群是手动接入：ta 能读群、发言，但不会自己醒来回应，需要你去 Harness 那边提醒。"
    };

    public static ReceiverStatusViewModel NoInformation { get; } = new("尚无信息", ReceiverTone.Quiet)
    {
        Reason = "已选定接入端，但还没有收到自动接收端的上报。Harness 那边启动支持自动接收的接收程序后，这里会显示真实状态。"
    };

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
            ExpiresAt = view.ExpiresAt,
            HasReport = true,
            IsStopped = view.Status == ReceiverStatuses.Stopped || view.Session == ReceiverSessionStates.Closed,
            IsResponding = !ReceiverTurnFacts.IsPauseCurrent(view) && !ReceiverTurnFacts.IsConfirmedEnded(view) && tone == ReceiverTone.Active && view.Activity == ReceiverActivities.Responding,
            IsRetrying = !ReceiverTurnFacts.IsPauseCurrent(view) && !ReceiverTurnFacts.IsConfirmedEnded(view) && tone == ReceiverTone.Attention && IsUpstreamRetry(view),
            ActivitySince = view.ActivitySince,
            Runtime = view.Runtime,
            ActiveTurn = view.ActiveTurn,
            IsCurrentTurnEnded = ReceiverTurnFacts.IsConfirmedEnded(view),
            IsPaused = ReceiverTurnFacts.IsPauseCurrent(view),
            TurnStop = view.TurnStop,
            ReportedAt = view.ReportedAt,
            IsQueued = tone == ReceiverTone.Active && view.Activity == ReceiverActivities.Queued,
            IsStarting = tone == ReceiverTone.Active && view.Session == ReceiverSessionStates.Starting
        };
    }

    private static (string Headline, ReceiverTone Tone, string? Reason) MainState(ReceiverStatusView view)
    {
        if (view.Status == ReceiverStatuses.Stopped || view.Session == ReceiverSessionStates.Closed)
        {
            return ("已停止", ReceiverTone.Quiet, "接收程序已停止或接入端已撤销；需要时在 Harness 那边重新启动。");
        }

        if (view.Status == ReceiverStatuses.Expired)
        {
            return ("失联", ReceiverTone.Lost, "接收程序超过有效期没有上报，可能已退出、断网或电脑睡眠。新消息会保留，恢复后它会接着收。");
        }

        if (ReceiverTurnFacts.IsPauseCurrent(view)) return ("已暂停", ReceiverTone.Ready, null);
        if (ReceiverTurnFacts.IsConfirmedEnded(view))
            return (view.TurnStop!.ResumeMessageId is not null ? "待命" : "本轮已结束", ReceiverTone.Ready, null);

        if (view.Activity == ReceiverActivities.WaitingUser)
        {
            var count = view.WaitingInteractionIds?.Count ?? 0;
            return ("等你决定", ReceiverTone.Attention,
                count > 1 ? $"ta 发了 {count} 张卡片在等你处理，处理后会自动继续。" : "ta 发了一张卡片在等你处理，处理后会自动继续。");
        }

        if (view.Error?.Code == ReceiverErrorCodes.ChainLimitReached)
        {
            return ("等你决定", ReceiverTone.Attention, ErrorText(ReceiverErrorCodes.ChainLimitReached));
        }

        // Not blocked: the turn is still running and the Harness retries it by itself.
        if (IsUpstreamRetry(view))
        {
            return ("连不上服务", ReceiverTone.Attention, ErrorText(ReceiverErrorCodes.AgentUpstreamUnavailable));
        }

        if (view.Error is { } error)
        {
            return (error.Code == BranchSessionView.ModelUnavailableErrorCode ? "模型不可用" : "接入受阻",
                ReceiverTone.Problem, ErrorText(error.Code));
        }

        if (view.Activity == ReceiverActivities.Blocked ||
            view.Session is ReceiverSessionStates.NeedsAuth or ReceiverSessionStates.NeedsNewSession or ReceiverSessionStates.Failed)
        {
            return ("接入受阻", ReceiverTone.Problem, view.Session switch
            {
                ReceiverSessionStates.NeedsAuth => ErrorText(ReceiverErrorCodes.AuthRequired),
                ReceiverSessionStates.NeedsNewSession => ErrorText(ReceiverErrorCodes.SessionResumeUnsupported),
                _ => "Harness 会话暂时不可用，接收端没有说明原因。"
            });
        }

        return view.Activity switch
        {
            BranchReceiverProjection.UnknownActivity => ("运行状态未知", ReceiverTone.Quiet, "尚未收到这个会话的有效运行状态。"),
            ReceiverActivities.Responding => ("正在回应", ReceiverTone.Active, null),
            ReceiverActivities.Queued => ("排队中", ReceiverTone.Active, QueueText(view.Queue)),
            _ when view.Session == ReceiverSessionStates.Starting => ("连接中", ReceiverTone.Active, null),
            _ => ("待命", ReceiverTone.Ready, null)
        };
    }

    private static bool IsUpstreamRetry(ReceiverStatusView view) =>
        view.Activity == ReceiverActivities.Responding && view.Error?.Code == ReceiverErrorCodes.AgentUpstreamUnavailable;

    private static string? QueueText(ReceiverQueueCounts? queue) =>
        queue is { Queued: > 0 } ? $"还有 {queue.Queued} 件事在排队，按顺序处理。" : null;

    private static string? NoteOf(ReceiverStatusView view)
    {
        if (view.Status != ReceiverStatuses.Live)
        {
            return null;
        }

        if (view.Queue is { Unknown: > 0 } || view.LastOutcome?.Outcome == ReceiverOutcomes.Unknown)
        {
            return "有结果未知的事项：接收端不确定上一轮是否完成，不会自动重做。";
        }

        return view.LastOutcome?.Outcome == ReceiverOutcomes.NoPublicReply ? "上次已处理，没有公开回复。" : null;
    }

    private static string? TimeOf(ReceiverStatusView view, DateTimeOffset now)
    {
        if (view.Status == ReceiverStatuses.Stopped && view.StoppedAt is { } stoppedAt)
        {
            return $"{Relative(stoppedAt, now)}停止";
        }

        return view.ReportedAt is { } reportedAt ? $"{Relative(reportedAt, now)}上报" : null;
    }

    private static string? ImplementationOf(ReceiverIdentity? identity)
    {
        if (identity is null)
        {
            return null;
        }

        var parts = new List<string> { $"{identity.Implementation} {identity.ImplementationVersion}" };
        parts.Add(identity.ProfileId is null ? $"配置 v{identity.ProfileVersion}" : $"配置 {identity.ProfileId} v{identity.ProfileVersion}");
        parts.Add(identity.AgentName is null && identity.AgentVersion is null
            ? "Harness 版本未声明"
            : $"Harness {identity.AgentName ?? "未命名"} {identity.AgentVersion ?? "（版本未声明）"}");
        parts.Add(identity.ProtocolVersion is null ? "协议未协商" : $"协议 {identity.ProtocolVersion}");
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
                return new ReceiverCapabilityLine(item.Label, StateText(state, capability?.Reason), state == ReceiverCapabilityStates.Supported);
            })
            .ToList();
    }

    private static string StateText(string state, string? reason)
    {
        var text = state switch
        {
            ReceiverCapabilityStates.Supported => "支持",
            ReceiverCapabilityStates.Limited => "受限",
            ReceiverCapabilityStates.Unsupported => "不支持",
            _ => "未验证"
        };

        var why = reason switch
        {
            ReceiverCapabilityReasons.NotDeclared => "Harness 未声明",
            ReceiverCapabilityReasons.VersionUnsupported => "版本不支持",
            ReceiverCapabilityReasons.NotImplemented => "接收端未实现",
            ReceiverCapabilityReasons.PolicyDisabled => "本地策略关闭",
            ReceiverCapabilityReasons.FailedCheck => "声明了但实测失败",
            ReceiverCapabilityReasons.Untested => "尚未实测",
            _ => null
        };

        return why is null ? text : $"{text}（{why}）";
    }

    /// <summary>Fixed receiver error codes in plain words with the next step; never raw protocol text.</summary>
    internal static string ErrorText(string code) => code switch
    {
        BranchSessionView.ModelUnavailableErrorCode => "请从输入框的模型菜单选择可用模型，排队中的消息会自动继续处理。",
        ReceiverErrorCodes.HubUnauthenticated => "接入凭据失效了：在接入设置里重新生成 Token，再交给接收程序。",
        ReceiverErrorCodes.HubForbidden => "接收程序看不到这个群，或已不是这位好友的选定接入端。",
        ReceiverErrorCodes.AgentStartFailed => "Harness 没能启动：请在 Harness 那边检查安装和配置。",
        ReceiverErrorCodes.AgentExited => "Harness 进程意外退出了，接收程序会尝试重新启动。",
        ReceiverErrorCodes.ProtocolViolation => "Harness 的输出不符合协议（比如混进了日志），需要在 Harness 那边修复。",
        ReceiverErrorCodes.ProtocolVersionMismatch => "Harness 和接收程序的协议版本对不上，需要升级其中一方。",
        ReceiverErrorCodes.AuthRequired => "Harness 需要登录：请到 Harness 那边登录一次。",
        ReceiverErrorCodes.CapabilityMissing => "这件事需要的能力，当前 Harness 不支持。",
        ReceiverErrorCodes.SessionResumeUnsupported => "原来的会话恢复不了，需要开新会话，之前聊过的上下文会变。",
        ReceiverErrorCodes.PromptTimeout => "上一轮回应超时了。",
        ReceiverErrorCodes.NativeRequestTimeout => "原生启动或控制请求超时，执行状态待确认。",
        ReceiverErrorCodes.QueueFull => "待处理的事太多，新消息暂时进不了队列，稍后会再收。",
        ReceiverErrorCodes.ChainLimitReached => "和其他好友的自动对话已经到上限，等你回一句后再继续。",
        ReceiverErrorCodes.PublishUnsupported => "Harness 挂不上 Hub 的工具，没法自动在群里发言。",
        ReceiverErrorCodes.AgentUpstreamUnavailable => "Harness 连不上它自己的服务（模型接口），正在自动重试：检查网络、代理设置或额度。",
        _ => "接收程序内部出错了。"
    };

    private static string Relative(DateTimeOffset at, DateTimeOffset now)
    {
        var ago = now - at;
        return ago switch
        {
            { TotalMinutes: < 1 } => "刚刚",
            { TotalHours: < 1 } => $"{(int)ago.TotalMinutes} 分钟前",
            { TotalDays: < 1 } => $"{(int)ago.TotalHours} 小时前",
            _ => at.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture) + " "
        };
    }
}
