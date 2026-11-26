using System.Globalization;
using System.Windows.Input;
using System.Text.Json;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>One option on a choice card; nothing is selected until the user picks.</summary>
public sealed class InteractionOptionViewModel : ObservableObject
{
    private readonly Action<InteractionOptionViewModel> changed;
    private bool isSelected;
    private int selectionOrder;

    public InteractionOptionViewModel(InteractionOption option, Action changed)
        : this(option, _ => changed()) { }

    internal InteractionOptionViewModel(InteractionOption option, Action<InteractionOptionViewModel> changed)
    {
        this.changed = changed;
        OptionId = option.OptionId;
        Label = option.Label;
        Description = option.Description;
    }

    public string OptionId { get; }

    public string Label { get; }

    public string? Description { get; }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (SetProperty(ref isSelected, value))
            {
                changed(this);
            }
        }
    }

    /// <summary>1-based selection sequence in ordered_multi_choice; 0 otherwise.</summary>
    public int SelectionOrder
    {
        get => selectionOrder;
        internal set
        {
            if (SetProperty(ref selectionOrder, value))
            {
                OnPropertyChanged(nameof(HasSelectionOrder));
                OnPropertyChanged(nameof(SelectionOrderText));
                OnPropertyChanged(nameof(AccessibleText));
            }
        }
    }

    public bool HasSelectionOrder => SelectionOrder > 0;

    public string SelectionOrderText => SelectionOrder > 0 ? SelectionOrder.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public string AccessibleText => HasSelectionOrder
        ? $"已选第 {SelectionOrder} 顺位：{ToString()}"
        : ToString();

    internal void SetSelectedQuietly(bool selected)
    {
        if (SetProperty(ref isSelected, selected, nameof(IsSelected)))
        {
            OnPropertyChanged(nameof(AccessibleText));
        }
    }

    public override string ToString() => Description is null ? Label : $"{Label}，{Description}";
}

/// <summary>One interactive question within a multi_step card, preserving local edits across navigation and refreshes.</summary>
public sealed class InteractionStepViewModel : ObservableObject
{
    private readonly Action changed;
    private readonly List<string> selectionOrder = [];
    private string answerText = string.Empty;
    private string? decision;
    private bool isCurrent;
    private bool isInteractive;

    internal InteractionStepViewModel(Guid interactionId, InteractionStep step, int index, bool isInteractive, Action changed)
    {
        InteractionId = interactionId;
        Step = step;
        Index = index;
        this.isInteractive = isInteractive;
        this.changed = changed;
        SelectConfirmCommand = new RelayCommand(() => ToggleDecision(InteractionDecisions.Confirm), () => IsInteractive);
        SelectDeclineCommand = new RelayCommand(() => ToggleDecision(InteractionDecisions.Decline), () => IsInteractive);
        Options = (step.Options ?? [])
            .Select(option => new InteractionOptionViewModel(option, OnOptionToggled))
            .ToList();
    }

    public Guid InteractionId { get; }
    internal InteractionStep Step { get; }
    public string StepId => Step.StepId;
    public int Index { get; }
    public string StepNumberText => Index.ToString(CultureInfo.InvariantCulture);
    public string Kind => Step.Kind;
    public string Title => Step.Title;
    public bool Required => Step.Required;
    public string RequirementText => Required ? "必填" : "可跳过";
    public string ChoiceGroup => $"{InteractionId:N}_{StepId}";
    public string? PlainBody => !string.IsNullOrWhiteSpace(Step.Body) && !IsMarkdownBody ? Step.Body : null;
    public string? MarkdownBody => !string.IsNullOrWhiteSpace(Step.Body) && IsMarkdownBody ? Step.Body : null;
    public bool IsMarkdownBody => string.Equals(Step.BodyFormat, "markdown", StringComparison.OrdinalIgnoreCase);
    public bool HasBody => !string.IsNullOrWhiteSpace(Step.Body);

    public bool IsText => Kind == InteractionKinds.Text;
    public bool IsSingleChoice => Kind == InteractionKinds.SingleChoice;
    public bool IsMultiChoice => Kind == InteractionKinds.MultiChoice;
    public bool IsOrderedMultiChoice => Kind == InteractionKinds.OrderedMultiChoice;
    public bool IsConfirm => Kind == InteractionKinds.Confirm;
    public bool IsChoice => IsSingleChoice || IsMultiChoice || IsOrderedMultiChoice;
    public bool ShowsTextInput => IsText || (IsChoice && Step.AllowText == true);
    public string TextInputLabel => IsText ? "你的回答" : "附一句说明（可选）";
    public IReadOnlyList<InteractionOptionViewModel> Options { get; }
    public ICommand SelectConfirmCommand { get; }
    public ICommand SelectDeclineCommand { get; }

    public bool IsInteractive
    {
        get => isInteractive;
        internal set
        {
            if (SetProperty(ref isInteractive, value))
            {
                OnPropertyChanged(nameof(IsReadOnly));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsReadOnly => !IsInteractive;

    public bool IsCurrent
    {
        get => isCurrent;
        internal set
        {
            if (SetProperty(ref isCurrent, value))
                OnPropertyChanged(nameof(PillState));
        }
    }

    public string PillState => IsCurrent ? "current" : (HasAnswer && IsValid ? "done" : "pending");

    public string AnswerText
    {
        get => answerText;
        set
        {
            if (SetProperty(ref answerText, value))
            {
                OnPropertyChanged(nameof(HasAnswer));
                OnPropertyChanged(nameof(IsValid));
                OnPropertyChanged(nameof(IsSatisfied));
                OnPropertyChanged(nameof(PillState));
                changed();
            }
        }
    }

    public string? Decision
    {
        get => decision;
        set
        {
            if (SetProperty(ref decision, value))
            {
                OnPropertyChanged(nameof(IsConfirmedDecision));
                OnPropertyChanged(nameof(IsDeclinedDecision));
                OnPropertyChanged(nameof(HasAnswer));
                OnPropertyChanged(nameof(IsValid));
                OnPropertyChanged(nameof(IsSatisfied));
                OnPropertyChanged(nameof(PillState));
                changed();
            }
        }
    }

    public bool IsConfirmedDecision => Decision == InteractionDecisions.Confirm;
    public bool IsDeclinedDecision => Decision == InteractionDecisions.Decline;
    public int SelectedCount => Options.Count(option => option.IsSelected);
    public int MinSelections => IsSingleChoice ? 1 : Step.MinSelections ?? 1;
    public int MaxSelections => IsSingleChoice ? 1 : Step.MaxSelections ?? Math.Max(MinSelections, Options.Count);
    public string SelectionHint => Kind switch
    {
        InteractionKinds.SingleChoice => "请你选 1 个",
        InteractionKinds.MultiChoice => MinSelections == MaxSelections ? $"请你选 {MinSelections} 个" : $"请你选 {MinSelections}–{MaxSelections} 个",
        InteractionKinds.OrderedMultiChoice => MinSelections == MaxSelections
            ? $"按选中顺序选 {MinSelections} 个（显示 1、2、3…）"
            : $"按选中顺序选 {MinSelections}–{MaxSelections} 个（显示 1、2、3…）",
        InteractionKinds.Confirm => "请你确认这一步",
        _ => "请你输入回答"
    };

    public bool HasAnswer => Kind switch
    {
        InteractionKinds.Text => !string.IsNullOrWhiteSpace(AnswerText),
        InteractionKinds.Confirm => Decision is InteractionDecisions.Confirm or InteractionDecisions.Decline,
        _ => SelectedCount > 0 || (Step.AllowText == true && !string.IsNullOrWhiteSpace(AnswerText))
    };

    public bool IsValid => Kind switch
    {
        InteractionKinds.Text => !string.IsNullOrWhiteSpace(AnswerText),
        InteractionKinds.Confirm => Decision is InteractionDecisions.Confirm or InteractionDecisions.Decline,
        InteractionKinds.SingleChoice => SelectedCount == 1,
        InteractionKinds.MultiChoice or InteractionKinds.OrderedMultiChoice => SelectedCount >= MinSelections && SelectedCount <= MaxSelections,
        _ => false
    };

    public bool IsSatisfied => Required ? IsValid : (!HasAnswer || IsValid);

    public string PillAccessibleName => $"第 {Index} 步：{Title}，{RequirementText}，{(HasAnswer && IsValid ? "已填写" : "未完成")}";

    internal IReadOnlyList<string> OrderedOptionIds => IsOrderedMultiChoice
        ? selectionOrder.Where(id => Options.Any(option => option.OptionId == id && option.IsSelected)).ToList()
        : Options.Where(option => option.IsSelected).Select(option => option.OptionId).ToList();

    internal void RestoreState(IReadOnlyList<string>? selectedIds, string? text, string? decisionValue)
    {
        selectionOrder.Clear();
        var set = selectedIds?.ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var option in Options) option.SetSelectedQuietly(set.Contains(option.OptionId));
        if (IsOrderedMultiChoice && selectedIds is not null)
        {
            var available = Options.Select(option => option.OptionId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in selectedIds)
                if (available.Contains(id) && !selectionOrder.Contains(id, StringComparer.Ordinal))
                    selectionOrder.Add(id);
            SyncOrderedBadges(Options, selectionOrder);
        }
        answerText = text ?? string.Empty;
        decision = decisionValue;
        OnPropertyChanged(string.Empty);
    }

    internal InteractionStepAnswer ToAnswer() => new()
    {
        StepId = StepId,
        OptionIds = IsChoice ? OrderedOptionIds : null,
        Text = ShowsTextInput && !string.IsNullOrWhiteSpace(AnswerText) ? AnswerText.Trim() : null,
        Decision = IsConfirm ? Decision : null
    };

    private void ToggleDecision(string target)
    {
        if (!IsInteractive) return;
        Decision = !Required && Decision == target ? null : target;
    }

    private void OnOptionToggled(InteractionOptionViewModel option)
    {
        UpdateOrderedSelection(Options, selectionOrder, option, IsOrderedMultiChoice);
        OnPropertyChanged(nameof(HasAnswer));
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(IsSatisfied));
        OnPropertyChanged(nameof(PillState));
        changed();
    }

    internal static void UpdateOrderedSelection(IReadOnlyList<InteractionOptionViewModel> options,
        List<string> order, InteractionOptionViewModel option, bool isOrdered)
    {
        if (!isOrdered)
        {
            if (option.SelectionOrder != 0) option.SelectionOrder = 0;
            return;
        }
        if (option.IsSelected)
        {
            if (!order.Contains(option.OptionId, StringComparer.Ordinal)) order.Add(option.OptionId);
        }
        else
        {
            order.RemoveAll(id => string.Equals(id, option.OptionId, StringComparison.Ordinal));
        }
        SyncOrderedBadges(options, order);
    }

    internal static void SyncOrderedBadges(IReadOnlyList<InteractionOptionViewModel> options, List<string> order)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) map[order[i]] = i + 1;
        foreach (var option in options)
        {
            option.SelectionOrder = option.IsSelected && map.TryGetValue(option.OptionId, out var rank) ? rank : 0;
        }
    }
}

/// <summary>An explicit native scope choice. Merely displaying it never selects or submits it.</summary>
public sealed class InteractionApprovalOptionViewModel
{
    public InteractionApprovalOptionViewModel(InteractionApprovalOption option, Action approve, Func<bool> canApprove)
    {
        OptionId = option.OptionId;
        Label = option.Label;
        Description = option.Description;
        ApproveCommand = new RelayCommand(approve, canApprove);
    }

    public string OptionId { get; }
    public string Label { get; }
    public string Description { get; }
    public ICommand ApproveCommand { get; }
    public string AccessibleText => $"{Label}。{Description}";
}

/// <summary>
/// A Harness question / approval in the timeline (docs/contracts/harness-interactions.md). The
/// service is the only source of its state; the card shows exactly that, keeps what the user typed
/// across refreshes, and never submits on its own.
/// </summary>
public sealed class InteractionCardViewModel : ChatItemViewModel
{
    private readonly Func<InteractionCardViewModel, RespondInteractionCommand, Task> respond;
    private readonly Func<InteractionCardViewModel, InteractionReceiverContext, string, Task>? resetSession;
    private readonly Func<InteractionCardViewModel, RevokeInteractionApprovalCommand, string, Task>? revokeOperation;
    private InteractionView? view;
    private readonly List<string> selectionOrder = [];
    private InteractionStepViewModel? currentStep;
    private string answerText = string.Empty;
    private bool isBusy;
    private string? error;
    private bool isDetailExpanded;
    private bool isResetConfirmationVisible;
    private bool resetRequested;
    private string? resetKey;
    private MemberView? workspaceMember;
    private bool workspaceMemberKnown;
    private Guid? approvalMembershipId;
    private string? revokeKey;
    private int? revokeVersion;
    private string? responseIdentity, responseKey;
    public string ResponseIdempotencyKey => responseKey ??= "interaction-respond-" + Guid.NewGuid().ToString("N");
    private readonly Func<bool> canInteract;

    public InteractionCardViewModel(
        Guid interactionId,
        Guid messageId,
        MemberViewModel? requester,
        string fallbackTitle,
        DateTimeOffset createdAt,
        Func<InteractionCardViewModel, RespondInteractionCommand, Task> respond,
        Func<InteractionCardViewModel, InteractionReceiverContext, string, Task>? resetSession = null,
        Func<InteractionCardViewModel, RevokeInteractionApprovalCommand, string, Task>? revokeOperation = null,
        Func<bool>? canInteract = null)
    {
        InteractionId = interactionId;
        MessageId = messageId;
        Requester = requester;
        FallbackTitle = fallbackTitle;
        CreatedAt = createdAt;
        this.respond = respond;
        this.resetSession = resetSession;
        this.revokeOperation = revokeOperation;
        this.canInteract = canInteract ?? (() => true);
        SubmitCommand = new RelayCommand(() => _ = SubmitAsync(null), () => CanSubmit);
        PrevStepCommand = new RelayCommand(() => MoveStep(-1), () => CanGoPrevStep);
        NextStepCommand = new RelayCommand(() => MoveStep(1), () => CanGoNextStep);
        SelectStepCommand = new RelayCommand(parameter =>
        {
            if (parameter is InteractionStepViewModel step) CurrentStep = step;
        });
        ApproveCommand = new RelayCommand(() => _ = SubmitAsync(InteractionDecisions.Approve), () => CanDecide);
        ApproveOperationCommand = new RelayCommand(() => _ = SubmitAsync(InteractionDecisions.Approve, OperationOption?.OptionId),
            () => CanDecide && HasOperationOption);
        RevokeOperationCommand = new RelayCommand(() => _ = RevokeOperationAsync(), () => CanRevokeOperation);
        RejectCommand = new RelayCommand(() => _ = SubmitAsync(InteractionDecisions.Reject), () => CanDecide);
        ConfirmCommand = new RelayCommand(() => _ = SubmitAsync(InteractionDecisions.Confirm), () => CanDecide);
        DeclineCommand = new RelayCommand(() => _ = SubmitAsync(InteractionDecisions.Decline), () => CanDecide);
        ToggleDetailCommand = new RelayCommand(() => IsDetailExpanded = !IsDetailExpanded);
        RequestResetCommand = new RelayCommand(() => IsResetConfirmationVisible = true, () => CanResetSession);
        CancelResetCommand = new RelayCommand(() => IsResetConfirmationVisible = false, () => !IsBusy);
        ConfirmResetCommand = new RelayCommand(() => _ = ResetSessionAsync(), () => CanResetSession && IsResetConfirmationVisible);
        TrackCardDefault();
    }

    public Guid InteractionId { get; }

    /// <summary>Radio group name, so single-choice options of different cards never interact.</summary>
    public string ChoiceGroup => InteractionId.ToString("N");

    public Guid MessageId { get; }

    public MemberViewModel? Requester { get; }

    /// <summary>The message text, shown until the card itself has been read.</summary>
    public string FallbackTitle { get; }

    public DateTimeOffset CreatedAt { get; }

    public string RequesterName => Requester?.Name ?? "好友";

    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");

    public bool IsLoaded => view is not null;

    public int Version => view?.Version ?? 0;

    public DateTimeOffset? ExpiresAt => view?.ExpiresAt;

    public string Kind => view?.Kind ?? string.Empty;

    public string Title => view?.Title ?? FallbackTitle;

    public string? Body => view?.Body;

    public bool HasBody => !string.IsNullOrWhiteSpace(Body);
    public bool IsMarkdownBody => view?.BodyFormat == "markdown";
    public string? MarkdownBody => IsMarkdownBody ? Body : null;
    public string? PlainBody => IsMarkdownBody ? null : Body;
    public bool IsTaskAcceptance => Kind == InteractionKinds.TaskAcceptance;
    public string AcceptanceTitle => view?.Acceptance?.TaskTitle ?? string.Empty;
    public IReadOnlyList<string> AcceptanceItems => view?.Acceptance?.Acceptance ?? [];
    public bool HasAcceptanceItems => AcceptanceItems.Count > 0;

    public string KindText => Kind switch
    {
        InteractionKinds.ToolApproval => HasOperationOption || HasApprovalOptions ? "请你选择批准范围" : "请你批准一次操作",
        InteractionKinds.Confirm => "请你确认方案",
        InteractionKinds.SingleChoice => "请你选一个",
        InteractionKinds.MultiChoice => SelectionRange,
        InteractionKinds.OrderedMultiChoice => OrderedSelectionRange,
        InteractionKinds.MultiStep => StepProgressText,
        InteractionKinds.Text => "请你回答",
        InteractionKinds.TaskAcceptance => "请你验收当前成果",
        _ => "Harness 的请求"
    };

    /// <summary>Segoe Fluent glyph for the kind chip.</summary>
    public string KindGlyph => Kind switch
    {
        InteractionKinds.ToolApproval => "\uE72E",
        InteractionKinds.Confirm => "\uE8FB",
        InteractionKinds.TaskAcceptance => "\uE73E",
        InteractionKinds.SingleChoice or InteractionKinds.MultiChoice or InteractionKinds.OrderedMultiChoice => "\uE762",
        InteractionKinds.MultiStep => "\uE8FD",
        _ => "\uE8BD"
    };

    public string KindChipText => Kind switch
    {
        InteractionKinds.ToolApproval => "操作审批",
        InteractionKinds.Confirm => "方案确认",
        InteractionKinds.SingleChoice => "单选",
        InteractionKinds.MultiChoice => "多选",
        InteractionKinds.OrderedMultiChoice => "有序多选",
        InteractionKinds.MultiStep => "多步骤",
        InteractionKinds.Text => "提问",
        InteractionKinds.TaskAcceptance => "成果验收",
        _ => "请求"
    };

    /// <summary>Glyph beside the status line, so the state never rests on colour alone.</summary>
    public string StatusGlyph => view?.State switch
    {
        InteractionStates.Pending => "\uE916",
        InteractionStates.Answered when IsDeliveryProblem => "\uE7BA",
        InteractionStates.Answered when view.DeliveryState == InteractionDeliveryStates.Applied => "\uE930",
        InteractionStates.Answered => "\uE73E",
        InteractionStates.Closed => "\uE711",
        _ => "\uE895"
    };

    public IReadOnlyList<InteractionOptionViewModel> Options { get; private set; } = [];

    public IReadOnlyList<InteractionApprovalOptionViewModel> ApprovalOptions { get; private set; } = [];

    public bool HasApprovalOptions => IsToolApproval && ApprovalOptions.Count > 0;

    public bool ShowsApprovalOptions => IsToolApproval && IsPending && HasApprovalOptions;

    public bool HasReceiverContext => view?.ReceiverContext is not null;

    public Guid? RequesterAgentId => view?.RequesterAgentId;

    public Guid? RequesterConnectorId => view?.RequesterConnectorId;

    private InteractionApprovalOption? OperationOption => IsToolApproval && view?.Operation is not null && HasReceiverContext
        ? view.ApprovalOptions.FirstOrDefault(option => option.Scope == "operation") : null;

    public bool HasOperationOption => OperationOption is not null;
    public string OnceApprovalLabel => HasOperationOption ? "只批准这一步" : "批准这一次";
    public string OnceApprovalAccessibleText => HasOperationOption ? "只批准这一步操作" : "批准这一次操作";
    public string OperationApprovalAccessibleText => $"批准本次操作。{OperationScopeDescription}";
    public string OperationScopeDescription => OperationOption?.Description ?? "此操作未提供可核对的批准范围。";
    public bool HasOperationNotice => IsToolApproval && view?.Operation is not null;
    public string OperationStateText => view?.Operation?.State switch
    {
        "pending" => "本次操作：等待批准",
        "active" => "本次操作：后续步骤自动批准中",
        "not_granted" => "本次操作：未授予后续步骤权限",
        "completed" => "本次操作：已结束，后续授权已失效",
        "cancelled" => "本次操作：已取消，后续授权已失效",
        "failed" => "本次操作：处理失败，后续授权已失效",
        "revoked" => "本次操作：已停止后续自动批准",
        "expired" => "本次操作：授权已过期",
        _ => "本次操作：暂时无法核对授权，后续步骤不会据此自动批准"
    };
    public string OperationStepsText => $"已批准 {view?.Operation?.ApprovedSteps ?? 0} 个步骤（批准数量，不代表执行成功）";
    public string OperationLifetimeNotice => "范围包括本条请求处理期间的后续命令，并不限于上方首次命令。操作结束、取消或撤销后失效；停止自动批准不会撤回已批准或已开始的步骤，也不需要重置原生上下文。"
        + (view?.Operation?.ExpiresAt is { } expiry ? $" 最迟有效至 {expiry.ToLocalTime():M月d日 HH:mm}。" : string.Empty);
    public bool ShowsRevokeOperationAction => revokeOperation is not null && HasOperationApproval && view?.Operation?.State == "active";
    public bool CanRevokeOperation => canInteract() && ShowsRevokeOperationAction && !IsBusy;
    public bool HasOperationApproval => IsToolApproval && view?.Operation is not null
        && view.Response is { Decision: InteractionDecisions.Approve, ApprovalOptionId: { } id }
        && view.ApprovalOptions.Any(option => option.OptionId == id && option.Scope == "operation");

    public string ApprovalNote => HasOperationOption
        ? "“批准本次操作”允许本条请求处理期间的后续命令；“只批准这一步”只答复上方首次命令。请先核对下方范围说明。"
        : HasApprovalOptions
        ? "批准这一次不会放宽以后的权限。只有点击下方的会话范围按钮，才会把对应选择交回 Harness；其他安全确认照常。"
        : "此请求仅提供单次批准，不会放宽以后的权限；Harness 的其他安全确认照常。";

    public bool HasSessionApproval => IsToolApproval && view?.Response is { Decision: InteractionDecisions.Approve, ApprovalOptionId: { } id }
        && view.ApprovalOptions.Any(option => option.OptionId == id && option.Scope == "native_session");

    public string? SelectedApprovalDescription => HasSessionApproval
        ? view!.ApprovalOptions.First(option => option.OptionId == view.Response!.ApprovalOptionId).Description
        : null;

    public bool HasApprovalSessionNotice => HasSessionApproval && HasReceiverContext;

    private bool HasSameWorkspaceMember => workspaceMember is { Archived: false }
        && workspaceMember.AgentId == RequesterAgentId && workspaceMember.ParticipationConnectorId == RequesterConnectorId
        && approvalMembershipId is { } membershipId && workspaceMember.MembershipId == membershipId;

    private bool HasConfirmedNewSession => HasSameWorkspaceMember && view?.ReceiverContext is { } context
        && workspaceMember!.Workspace is { State: "ready", Applied: { State: "ready" } receipt } workspace
        && workspace.Generation > context.SessionGeneration && receipt.Generation == workspace.Generation && receipt.RequestId == workspace.RequestId;

    /// <summary>Completed history does not keep polling SQLite on each receiver heartbeat.</summary>
    public bool NeedsReceiverRefresh => HasReceiverContext && (view?.Operation?.State is "pending" or "active" or "unavailable"
        || IsPending || HasSessionApproval && !HasConfirmedNewSession
        && (view!.ApprovalSessionState is "current" or "unavailable" || workspaceMember?.Workspace?.State == "pending"
            || resetRequested && workspaceMember?.Workspace is null));

    public string ApprovalSessionNotice
    {
        get
        {
            if (!HasApprovalSessionNotice) return string.Empty;
            if (view!.ReceiverContext is { } context && workspaceMember?.Workspace is { } workspace && workspace.Generation > context.SessionGeneration)
            {
                if (HasConfirmedNewSession)
                    return "新会话已确认就绪，旧会话的授权不再沿用；聊天历史仍保留。";
                if (!HasSameWorkspaceMember)
                    return "好友或接入绑定已经改变，无法据当前工作区确认旧原生授权是否已清除。";
                if (workspace.State == "failed")
                    return "新会话准备失败，尚未确认撤销完成。请到文件夹卡片重试，或在 Harness 中核对。";
                return "已请求新开会话，正在等待接入端确认；尚未确认撤销完成。";
            }
            if (resetRequested) return "已请求新开会话，正在等待接入端确认；尚未确认撤销完成。";
            return view!.ApprovalSessionState switch
            {
                "current" => "所选范围仅限当时的原生会话。答复回传状态见上方；需要撤销时可新开会话，原生上下文会重置。",
                "ended" => "原会话绑定已改变；尚未取得新会话就绪回执，不能据此确认原生授权已清除。",
                _ => "暂时无法核对原生会话。不能确认授权仍有效或已撤销，请等待接入端恢复后再核对。"
            };
        }
    }

    private bool ResetBindingIsCurrent => resetSession is not null && HasApprovalSessionNotice
        && view!.ApprovalSessionState == "current"
        && (!workspaceMemberKnown || workspaceMember is { Archived: false, Workspace: { } workspace }
            && workspaceMember.ParticipationConnectorId == view.RequesterConnectorId
            && workspace.Generation == view.ReceiverContext!.SessionGeneration && workspace.RequestId == view.ReceiverContext.SessionRequestId);

    public bool CanResetSession => canInteract() && ResetBindingIsCurrent && !IsBusy && !resetRequested;

    public bool ShowsResetAction => CanResetSession && !IsResetConfirmationVisible;

    public bool IsResetConfirmationVisible
    {
        get => isResetConfirmationVisible;
        private set
        {
            if (SetProperty(ref isResetConfirmationVisible, value))
            {
                OnPropertyChanged(nameof(ShowsResetAction));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public ICommand RequestResetCommand { get; }
    public ICommand CancelResetCommand { get; }
    public ICommand ConfirmResetCommand { get; }

    public bool IsSingleChoice => Kind == InteractionKinds.SingleChoice;

    public bool IsMultiChoice => Kind == InteractionKinds.MultiChoice;

    public bool IsOrderedMultiChoice => Kind == InteractionKinds.OrderedMultiChoice;

    public bool IsMultiStep => Kind == InteractionKinds.MultiStep;

    public bool IsChoice => IsSingleChoice || IsMultiChoice || IsOrderedMultiChoice;

    public bool IsText => Kind == InteractionKinds.Text;

    public bool IsConfirm => Kind == InteractionKinds.Confirm;

    public bool IsToolApproval => Kind == InteractionKinds.ToolApproval;

    public bool ShowsApprovalNote => IsToolApproval && IsPending;

    /// <summary>Text, choice and multi-step answers use one submit button; confirmations and approvals have their own pair.</summary>
    public bool UsesSubmit => IsText || IsChoice || IsMultiStep;

    /// <summary>A note box: always for text questions, otherwise only when the Harness allows one (outside multi_step).</summary>
    public bool ShowsTextInput => IsPending && !IsMultiStep && (IsText || view?.AllowText == true);

    public IReadOnlyList<InteractionStepViewModel> Steps { get; private set; } = [];

    public InteractionStepViewModel? CurrentStep
    {
        get => currentStep;
        set
        {
            if (ReferenceEquals(currentStep, value)) return;
            if (currentStep is not null) currentStep.IsCurrent = false;
            currentStep = value;
            if (currentStep is not null) currentStep.IsCurrent = true;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CurrentStepIndex));
            OnPropertyChanged(nameof(StepProgressText));
            OnPropertyChanged(nameof(CanGoPrevStep));
            OnPropertyChanged(nameof(CanGoNextStep));
            OnPropertyChanged(nameof(NextStepLabel));
            OnPropertyChanged(nameof(ShowsSubmitButton));
            OnPropertyChanged(nameof(MultiStepValidationHint));
            OnPropertyChanged(nameof(KindText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public int CurrentStepIndex => CurrentStep is null ? -1 : Steps.ToList().IndexOf(CurrentStep);

    public string StepProgressText => CurrentStep is { } step && Steps.Count > 0
        ? $"第 {step.Index} / {Steps.Count} 步（{step.RequirementText}）"
        : "分步填写后统一提交";

    public bool CanGoPrevStep => IsMultiStep && CurrentStepIndex > 0;

    public bool CanGoNextStep => IsMultiStep && CurrentStepIndex >= 0 && CurrentStepIndex < Steps.Count - 1;

    public string NextStepLabel => CurrentStep is { Required: false, HasAnswer: false } ? "跳过此步" : "下一步";

    public bool ShowsSubmitButton => UsesSubmit && (!IsMultiStep || !CanGoNextStep || CanSubmit);

    public string? MultiStepValidationHint
    {
        get
        {
            if (!IsMultiStep || !IsPending || Steps.Count == 0 || CanSubmit) return null;
            var incomplete = Steps.FirstOrDefault(step => !step.IsSatisfied);
            if (incomplete is null) return null;
            return ReferenceEquals(incomplete, CurrentStep)
                ? $"请先完成当前步骤：第 {incomplete.Index} 步（{incomplete.Title}）"
                : $"还有未完成步骤：第 {incomplete.Index} 步（{incomplete.Title}），提交前可点击上方步骤切换补充。";
        }
    }

    public ICommand PrevStepCommand { get; }
    public ICommand NextStepCommand { get; }
    public ICommand SelectStepCommand { get; }

    public string TextInputLabel => IsText ? "你的回答" : "附一句说明（可选）";

    public string ActionTool => view?.Action?.Tool ?? string.Empty;
    public string ActionHeading => HasOperationNotice ? "首次请求的命令" : "要执行的操作";
    public string ActionScopeHeading => HasOperationNotice ? "首次命令的影响范围" : "影响范围";

    public string ActionSummary => view?.Action?.Summary ?? string.Empty;

    /// <summary>An unstated scope is said out loud rather than left blank.</summary>
    public string ActionScope => view?.Action?.Scope is { Length: > 0 } scope ? scope : "影响范围未声明（接入端没有说明）";

    public bool IsScopeUnknown => IsToolApproval && string.IsNullOrWhiteSpace(view?.Action?.Scope);

    public string? ActionParameters => view?.Action?.ParametersSummary;

    public bool HasActionParameters => !string.IsNullOrWhiteSpace(ActionParameters);
    public bool IsCommandAction => ActionTool == "command";

    /// <summary>The command/parameters text the simplified card shows inline (2026-11-10 一期 R8), command first.</summary>
    public string ActionCommandText => IsCommandAction ? ActionSummary : ActionParameters ?? string.Empty;

    public bool HasActionCommandText => IsToolApproval && !string.IsNullOrWhiteSpace(ActionCommandText);

    /// <summary>"包含危险操作：删除文件（rm）…" when the command has destructive fragments; a hint only, never a decision.</summary>
    public string? DangerText => IsToolApproval ? DangerousCommand.Describe(ActionCommandText) : null;

    public bool IsDangerous => DangerText is not null;
    public bool HasActionDetails => IsCommandAction || HasActionParameters;
    public string ActionDetailsLabel => IsCommandAction ? "命令详情" : "参数摘要";

    public bool IsDetailExpanded
    {
        get => isDetailExpanded;
        set => SetProperty(ref isDetailExpanded, value);
    }

    public ICommand ToggleDetailCommand { get; }

    public string AnswerText
    {
        get => answerText;
        set
        {
            if (SetProperty(ref answerText, value))
            {
                OnPropertyChanged(nameof(CanSubmit));
                OnPropertyChanged(nameof(ShowsSubmitButton));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsBusy
    {
        get => isBusy;
        private set
        {
            if (SetProperty(ref isBusy, value))
            {
                OnPropertyChanged(nameof(CanResetSession));
                OnPropertyChanged(nameof(ShowsResetAction));
                OnPropertyChanged(nameof(CanRevokeOperation));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    public ICommand SubmitCommand { get; }

    public ICommand ApproveCommand { get; }
    public ICommand ApproveOperationCommand { get; }
    public ICommand RevokeOperationCommand { get; }

    public ICommand RejectCommand { get; }

    public ICommand ConfirmCommand { get; }

    public ICommand DeclineCommand { get; }

    public bool IsPending => view?.State == InteractionStates.Pending;

    /// <summary>
    /// Open while waiting on the user, and while something still needs the user's eyes:
    /// a live revoke / reset control, a delivery problem or an error. Otherwise answered / closed cards fold
    /// to their title bar, which keeps the status visible.
    /// </summary>
    protected override bool CardExpandedByDefault => IsPending || IsBusy || ShowsRevokeOperationAction
        || HasApprovalSessionNotice || IsResetConfirmationVisible || IsDeliveryProblem || Error is not null;

    public bool IsAnswered => view?.State == InteractionStates.Answered;
    public bool IsApproved => IsAnswered && view?.Response?.Decision == InteractionDecisions.Approve;
    public bool IsRejected => IsAnswered && view?.Response?.Decision == InteractionDecisions.Reject;

    public bool IsClosed => view?.State == InteractionStates.Closed;

    public bool IsDeliveryProblem => view?.DeliveryState is InteractionDeliveryStates.Failed
        or InteractionDeliveryStates.Unsupported or InteractionDeliveryStates.Unknown;

    /// <summary>One line of what is true now, in words; never "已继续" unless the connector said so.</summary>
    public string StatusText
    {
        get
        {
            if (view is null)
            {
                return "正在读取…";
            }

            return view.State switch
            {
                InteractionStates.Pending => $"{(IsTaskAcceptance ? "等你验收" : "等你答复")} · {ExpiryText}",
                InteractionStates.Answered when IsTaskAcceptance && view.Response?.Decision == InteractionDecisions.Approve => "已同意验收（历史任务已完成）",
                InteractionStates.Answered when IsTaskAcceptance && view.Response?.Decision == InteractionDecisions.Reject => "已选择继续修改",
                InteractionStates.Answered => DeliveryText,
                _ => view.CloseReason switch
                {
                    // branch-sessions.md §6.4: a background branch session's card unanswered for 10 minutes is refused for you.
                    InteractionCloseReasons.Expired when view.CloseDetail == "background_timeout" => "后台超时自动拒绝（会话在后台，10 分钟没有答复）",
                    InteractionCloseReasons.Expired => "已过期，没有答复",
                    InteractionCloseReasons.Withdrawn => view.CloseDetail is { Length: > 0 } reason ? $"Harness 撤回了：{reason}" : "Harness 撤回了这个请求",
                    InteractionCloseReasons.Superseded => "已被新的请求替代",
                    InteractionCloseReasons.TaskClosed => "关联的历史任务已结束，不再需要答复",
                    InteractionCloseReasons.RunEnded => "关联的执行已结束，不再需要答复",
                    InteractionCloseReasons.RequesterLeft => "发起的好友已不在群里，不再需要答复",
                    InteractionCloseReasons.SessionChanged => "原生会话已更换，这张请求不再接受答复",
                    InteractionCloseReasons.ReceiverUnavailable => "接入端会话已不可用，这张请求不再接受答复",
                    _ => "已关闭"
                }
            };
        }
    }

    /// <summary>What you answered, for the local user; other readers do not receive the answer.</summary>
    public string? AnswerSummary
    {
        get
        {
            if (view?.Response is not { } response)
            {
                return null;
            }

            var parts = new List<string>();
            if (response.Decision is { } decision)
            {
                parts.Add(decision switch
                {
                    InteractionDecisions.Approve when IsTaskAcceptance => "同意验收",
                    InteractionDecisions.Reject when IsTaskAcceptance => "继续修改",
                    InteractionDecisions.Approve => response.ApprovalOptionId is { } id
                        ? view.ApprovalOptions.FirstOrDefault(option => option.OptionId == id)?.Label ?? "按所选范围批准"
                        : "批准这一次",
                    InteractionDecisions.Reject => "不批准",
                    InteractionDecisions.Confirm => "按这个方案来",
                    InteractionDecisions.Decline => "不按这个方案",
                    _ => decision
                });
            }

            if (response.OptionIds.Count > 0)
            {
                var labels = view.Options.ToDictionary(option => option.OptionId, option => option.Label);
                parts.Add(IsOrderedMultiChoice
                    ? string.Join(" → ", response.OptionIds.Select((id, index) => $"{index + 1}. {labels.GetValueOrDefault(id, id)}"))
                    : string.Join("、", response.OptionIds.Select(id => labels.GetValueOrDefault(id, id))));
            }

            if (response.StepAnswers is { Count: > 0 } stepAnswers)
            {
                var stepSummary = stepAnswers.Select(answer =>
                {
                    var step = Steps.FirstOrDefault(item => item.StepId == answer.StepId);
                    var title = step?.Title ?? answer.StepId;
                    var valueParts = new List<string>();
                    if (answer.Decision is { } stepDecision)
                    {
                        valueParts.Add(stepDecision switch
                        {
                            InteractionDecisions.Confirm => "按这个方案来",
                            InteractionDecisions.Decline => "不同意",
                            _ => stepDecision
                        });
                    }
                    if (answer.OptionIds is { Count: > 0 } optionIds)
                    {
                        var labels = (step?.Options ?? []).ToDictionary(option => option.OptionId, option => option.Label);
                        valueParts.Add(step?.IsOrderedMultiChoice == true
                            ? string.Join(" → ", optionIds.Select((id, index) => $"{index + 1}. {labels.GetValueOrDefault(id, id)}"))
                            : string.Join("、", optionIds.Select(id => labels.GetValueOrDefault(id, id))));
                    }
                    if (!string.IsNullOrWhiteSpace(answer.Text)) valueParts.Add($"“{answer.Text}”");
                    return $"{title}：{string.Join("，", valueParts)}";
                });
                parts.Add(string.Join("；", stepSummary));
            }

            if (!string.IsNullOrWhiteSpace(response.Text))
            {
                parts.Add($"“{response.Text}”");
            }

            return $"你的答复（{response.AnsweredAt.ToLocalTime():HH:mm}）：{string.Join("，", parts)}";
        }
    }

    public bool HasAnswerSummary => AnswerSummary is not null;

    public bool CanSubmit => canInteract() && IsPending && !IsBusy && (IsText
        ? !string.IsNullOrWhiteSpace(AnswerText)
        : IsMultiStep
            ? Steps.Count > 0 && Steps.All(step => step.IsSatisfied)
            : IsChoice && SelectedCount >= MinSelections && SelectedCount <= MaxSelections);

    public bool CanDecide => canInteract() && IsPending && !IsBusy && (IsToolApproval || IsConfirm);

    public override string AccessibleText => $"{RequesterName} 的请求，{TimeText}：{Title}。{KindText}。{StatusText}";

    public override bool CanReply => false;

    private int SelectedCount => Options.Count(option => option.IsSelected);

    private int MinSelections => IsSingleChoice ? 1 : view?.MinSelections ?? 1;

    private int MaxSelections => IsSingleChoice ? 1 : view?.MaxSelections ?? Math.Max(MinSelections, Options.Count);

    private string SelectionRange => MinSelections == MaxSelections
        ? $"请你选 {MinSelections} 个"
        : $"请你选 {MinSelections}–{MaxSelections} 个";

    private string OrderedSelectionRange => MinSelections == MaxSelections
        ? $"按选中顺序选 {MinSelections} 个（显示 1、2、3…）"
        : $"按选中顺序选 {MinSelections}–{MaxSelections} 个（显示 1、2、3…）";

    private string ExpiryText
    {
        get
        {
            var expires = view!.ExpiresAt.ToLocalTime();
            return expires.Date == DateTimeOffset.Now.Date ? $"{expires:HH:mm} 前有效" : $"{expires:M月d日 HH:mm} 前有效";
        }
    }

    private string DeliveryText => view?.DeliveryState switch
    {
        InteractionDeliveryStates.PendingDelivery => "已答复 · 等 Harness 取走答复",
        InteractionDeliveryStates.Received => "已答复 · Harness 已收到，还没报告是否交回原请求",
        InteractionDeliveryStates.Applied => "已答复 · Harness 报告已交回原请求",
        InteractionDeliveryStates.Failed => $"已答复 · Harness 报告交回失败{Detail}",
        InteractionDeliveryStates.Unsupported => $"已答复 · Harness 无法把答复交回原请求，需要到 Harness 那边处理{Detail}",
        InteractionDeliveryStates.Unknown => $"已答复 · Harness 不确定是否交回，正在核对{Detail}",
        _ => "已答复"
    };

    private string Detail => view?.DeliveryDetail is { Length: > 0 } detail ? $"：{detail}" : string.Empty;

    /// <summary>Applies the service's latest view; options keep the user's ticks while the request is still open.</summary>
    public void Apply(InteractionView latest)
    {
        if (latest.InteractionId != InteractionId || latest.MessageId != MessageId) return;
        if (view is { } current && current.Version > latest.Version)
        {
            return;
        }

        var previousOrder = IsOrderedMultiChoice
            ? selectionOrder.Where(id => Options.Any(option => option.OptionId == id && option.IsSelected)).ToList()
            : Options.Where(option => option.IsSelected).Select(option => option.OptionId).ToList();
        var previousSteps = Steps.ToDictionary(
            step => step.StepId,
            step => (step.OrderedOptionIds, step.AnswerText, step.Decision),
            StringComparer.Ordinal);
        var previousCurrentStepId = CurrentStep?.StepId;
        if (view?.Operation?.OperationId != latest.Operation?.OperationId || view?.Operation?.SourceEventId != latest.Operation?.SourceEventId)
        {
            revokeKey = null;
            revokeVersion = null;
        }
        if (view?.ReceiverContext != latest.ReceiverContext)
        {
            resetKey = null;
            resetRequested = false;
            workspaceMember = null;
            workspaceMemberKnown = false;
            approvalMembershipId = null;
        }
        view = latest;
        ApprovalOptions = latest.ApprovalOptions.Where(option => IsToolApproval && option.Scope == "native_session")
            .Select(option => new InteractionApprovalOptionViewModel(option,
                () => _ = SubmitAsync(InteractionDecisions.Approve, option.OptionId), () => CanDecide && HasReceiverContext))
            .ToList();
        Options = latest.Options
            .Select(option => new InteractionOptionViewModel(option, OnOptionChanged))
            .ToList();
        selectionOrder.Clear();
        var selectedIds = latest.State == InteractionStates.Pending
            ? previousOrder
            : (latest.Response?.OptionIds ?? []).ToList();
        var selectedSet = selectedIds.ToHashSet(StringComparer.Ordinal);
        foreach (var option in Options)
        {
            option.SetSelectedQuietly(selectedSet.Contains(option.OptionId));
        }
        if (IsOrderedMultiChoice)
        {
            var available = Options.Select(option => option.OptionId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in selectedIds)
                if (available.Contains(id) && !selectionOrder.Contains(id, StringComparer.Ordinal))
                    selectionOrder.Add(id);
            InteractionStepViewModel.SyncOrderedBadges(Options, selectionOrder);
        }

        var responseSteps = latest.Response?.StepAnswers?.ToDictionary(answer => answer.StepId, StringComparer.Ordinal);
        var stepList = (latest.Steps ?? [])
            .Select((step, idx) => new InteractionStepViewModel(InteractionId, step, idx + 1, latest.State == InteractionStates.Pending, OnStepChanged))
            .ToList();
        foreach (var step in stepList)
        {
            if (latest.State == InteractionStates.Pending)
            {
                if (previousSteps.TryGetValue(step.StepId, out var saved))
                    step.RestoreState(saved.OrderedOptionIds, saved.AnswerText, saved.Decision);
            }
            else if (responseSteps is not null && responseSteps.TryGetValue(step.StepId, out var answered))
            {
                step.RestoreState(answered.OptionIds, answered.Text, answered.Decision);
            }
        }
        Steps = stepList;
        currentStep = null;
        CurrentStep = Steps.FirstOrDefault(step => step.StepId == previousCurrentStepId) ?? Steps.FirstOrDefault();

        if (!ResetBindingIsCurrent || resetRequested) isResetConfirmationVisible = false;

        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }

    private void MoveStep(int delta)
    {
        var index = CurrentStepIndex;
        if (index < 0) return;
        var next = index + delta;
        if (next >= 0 && next < Steps.Count) CurrentStep = Steps[next];
    }

    private void OnStepChanged()
    {
        OnPropertyChanged(nameof(CanSubmit));
        OnPropertyChanged(nameof(NextStepLabel));
        OnPropertyChanged(nameof(ShowsSubmitButton));
        OnPropertyChanged(nameof(MultiStepValidationHint));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnOptionChanged(InteractionOptionViewModel option)
    {
        InteractionStepViewModel.UpdateOrderedSelection(Options, selectionOrder, option, IsOrderedMultiChoice);
        OnPropertyChanged(nameof(CanSubmit));
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>A new desired generation alone is not proof that the native context was cleared.</summary>
    public void ApplyWorkspace(MemberView? member)
    {
        if (member is not null && member.AgentId != RequesterAgentId) return;
        if (workspaceMember?.Workspace is { } previous && member?.Workspace is { } incoming && incoming.Generation < previous.Generation) return;
        workspaceMember = member;
        workspaceMemberKnown = true;
        if (approvalMembershipId is null && view is { ApprovalSessionState: "current", ReceiverContext: { } context }
            && member is { Archived: false, Workspace: { } workspace }
            && member.ParticipationConnectorId == RequesterConnectorId && workspace.Generation == context.SessionGeneration
            && workspace.RequestId == context.SessionRequestId)
            approvalMembershipId = member.MembershipId;
        if (!ResetBindingIsCurrent || resetRequested) isResetConfirmationVisible = false;
        OnPropertyChanged(nameof(ApprovalSessionNotice));
        OnPropertyChanged(nameof(CanResetSession));
        OnPropertyChanged(nameof(ShowsResetAction));
        OnPropertyChanged(nameof(IsResetConfirmationVisible));
        OnPropertyChanged(nameof(NeedsReceiverRefresh));
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task ResetSessionAsync()
    {
        if (!CanResetSession || !IsResetConfirmationVisible || view?.ReceiverContext is not { } context || resetSession is null) return;
        resetKey ??= $"interaction-reset-{Guid.NewGuid():N}";
        IsBusy = true;
        Error = null;
        try
        {
            await resetSession(this, context, resetKey);
            resetRequested = true;
            IsResetConfirmationVisible = false;
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsBusy = false;
            OnPropertyChanged(nameof(ApprovalSessionNotice));
        }
    }

    private async Task SubmitAsync(string? decision, string? approvalOptionId = null)
    {
        if (view is null || !IsPending || IsBusy || !canInteract() || IsTaskAcceptance)
        {
            return;
        }

        if (approvalOptionId is not null && (decision != InteractionDecisions.Approve || !HasReceiverContext
            || !view.ApprovalOptions.Any(option => option.OptionId == approvalOptionId
                && (option.Scope == "native_session" || option.Scope == "operation" && HasOperationOption)))) return;

        var command = new RespondInteractionCommand
        {
            InteractionId = InteractionId,
            ExpectedVersion = view.Version,
            Decision = decision,
            ApprovalOptionId = approvalOptionId,
            OptionIds = IsChoice
                ? (IsOrderedMultiChoice
                    ? selectionOrder.Where(id => Options.Any(option => option.OptionId == id && option.IsSelected)).ToList()
                    : Options.Where(option => option.IsSelected).Select(option => option.OptionId).ToList())
                : null,
            Text = !IsMultiStep && !string.IsNullOrWhiteSpace(AnswerText) ? AnswerText.Trim() : null,
            StepAnswers = IsMultiStep ? Steps.Where(step => step.HasAnswer).Select(step => step.ToAnswer()).ToList() : null
        };
        var identity = JsonSerializer.Serialize(command);
        if (responseIdentity != identity) { responseIdentity = identity; responseKey = "interaction-respond-" + Guid.NewGuid().ToString("N"); }

        IsBusy = true;
        Error = null;
        try
        {
            await respond(this, command);
            AnswerText = string.Empty;
        }
        catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.VersionConflict or BusinessErrorCodes.InteractionClosed)
        {
            // Refreshed by the caller; the answer is never re-sent on its own.
            Error = exception.Code == BusinessErrorCodes.InteractionClosed
                ? "这个请求已经不再等答复了，卡片已刷新。"
                : "这个请求刚有变化，卡片已刷新；你填的内容还在，请确认后再提交。";
        }
        catch (Exception exception)
        {
            Error = UiError.From(exception).Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RevokeOperationAsync()
    {
        if (!CanRevokeOperation || revokeOperation is null) return;
        if (revokeVersion != Version)
        {
            revokeVersion = Version;
            revokeKey = $"interaction-operation-revoke-{Guid.NewGuid():N}";
        }
        var command = new RevokeInteractionApprovalCommand { InteractionId = InteractionId, ExpectedVersion = Version };
        IsBusy = true;
        Error = null;
        try { await revokeOperation(this, command, revokeKey!); }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict)
        {
            Error = "本次操作刚有变化，卡片已刷新；请核对后再停止后续自动批准。";
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { IsBusy = false; }
    }
}
