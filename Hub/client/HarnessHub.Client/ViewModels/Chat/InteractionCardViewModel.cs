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
using HarnessHub.Client.Localization;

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
        ? Loc.F("Chat.0196", SelectionOrder, ToString())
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
    public string RequirementText => Required ? Loc.T("Chat.0197") : Loc.T("Chat.0198");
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
    public string TextInputLabel => IsText ? Loc.T("Chat.0199") : Loc.T("Chat.0200");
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
        InteractionKinds.SingleChoice => Loc.T("Chat.0201"),
        InteractionKinds.MultiChoice => MinSelections == MaxSelections ? Loc.F("Chat.0202", MinSelections) : Loc.F("Chat.0203", MinSelections, MaxSelections),
        InteractionKinds.OrderedMultiChoice => MinSelections == MaxSelections
            ? Loc.F("Chat.0204", MinSelections)
            : Loc.F("Chat.0205", MinSelections, MaxSelections),
        InteractionKinds.Confirm => Loc.T("Chat.0206"),
        _ => Loc.T("Chat.0207")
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

    public string PillAccessibleName => Loc.F("Chat.0210", Index, Title, RequirementText, (HasAnswer && IsValid ? Loc.T("Chat.0208") : Loc.T("Chat.0209")));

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
public sealed class InteractionApprovalOptionViewModel : ObservableObject
{
    private const string OperationScopeZh = "允许接收端在处理本条请求时批准后续命令；处理结束、取消、撤销或授权到期即失效，不跨消息或会话。每个命令仍由 Hub 检查授权。";
    private const string OperationScopeEn = "Allow the receiver to approve subsequent commands while handling this request; ends when done, cancelled, revoked, or expired, and never spans messages or sessions. Hub still authorizes each command.";
    private const string NativeSessionZhPrefix = "仅此原生会话缓存的同类请求，由 ";
    private const string NativeSessionZhSuffix = " 判断匹配范围；不是允许所有操作。新开会话或接收端重启会重置原生上下文，聊天历史保留。";
    private const string NativeSessionEnPrefix = "Cached only for matching requests in this native session (";
    private const string NativeSessionEnSuffix = " determines the match scope; does not allow all actions). Starting a new session or restarting the receiver resets native context while preserving chat history.";
    private const string ClaudeExactBashZhPrefix = "本会话内再次运行完全相同的命令 Bash(";
    private const string ClaudeExactBashZhSuffix = ") 时不再询问；它出现在复合命令（&&、;）里时，其余部分照常审批。这条规则不区分工作目录；命令有任何不同、新开会话或接收端重启都会重新询问。";
    private const string ClaudeExactBashEnPrefix = "Skip future prompts in this session only for the exact command Bash(";
    private const string ClaudeExactBashEnSuffix = "); inside compound commands (&&, ;), other parts still ask. Applies regardless of working directory; any command change, new session, or receiver restart will prompt again.";

    private readonly string wireLabel;
    private readonly string wireDescription;
    private readonly string? descriptionKey;
    private readonly string? descriptionDetail;

    public InteractionApprovalOptionViewModel(InteractionApprovalOption option, Action approve, Func<bool> canApprove)
    {
        OptionId = option.OptionId;
        Scope = option.Scope;
        wireLabel = option.Label;
        wireDescription = option.Description;
        descriptionKey = option.DescriptionKey;
        descriptionDetail = option.DescriptionDetail;
        ApproveCommand = new RelayCommand(approve, canApprove);
        ObserveLanguage();
    }

    public string OptionId { get; }
    public string Scope { get; }
    public string Label => LocalizeLabel(OptionId, Scope, wireLabel);
    public string Description => LocalizeDescription(OptionId, Scope, wireDescription, descriptionKey, descriptionDetail);
    public ICommand ApproveCommand { get; }
    public string AccessibleText => Loc.IsEnglish ? $"{Label}. {Description}" : $"{Label}。{Description}";

    internal static string LocalizeLabel(string optionId, string scope, string label)
    {
        var trimmed = label?.Trim() ?? string.Empty;
        if (optionId == "operation" && scope == "operation"
            && (trimmed.Length == 0 || trimmed is "批准本次操作" or "Approve for this turn"))
        {
            return Loc.T("Chat.Approval.OperationLabel");
        }

        if (optionId == "native-session" && scope == "native_session"
            && (trimmed.Length == 0 || trimmed is "本会话内记住批准" or "Remember in this session"))
        {
            return Loc.T("Chat.Approval.NativeSessionLabel");
        }

        return label ?? string.Empty;
    }

    internal static string LocalizeDescription(string optionId, string scope, string description,
        string? descriptionKey = null, string? descriptionDetail = null)
    {
        if (!string.IsNullOrWhiteSpace(descriptionKey))
        {
            return descriptionKey.Trim() switch
            {
                "operation" when optionId == "operation" && scope == "operation" =>
                    Loc.T("Chat.Approval.OperationDescription"),
                "native_session_generic" when optionId == "native-session" && scope == "native_session"
                    && !string.IsNullOrWhiteSpace(descriptionDetail) =>
                    Loc.F("Chat.Approval.NativeSessionDescription", descriptionDetail.Trim()),
                "claude_exact_bash" when optionId == "native-session" && scope == "native_session"
                    && !string.IsNullOrWhiteSpace(descriptionDetail) =>
                    Loc.F("Chat.Approval.ClaudeExactBashDescription", descriptionDetail),
                // Scope/option mismatch, missing detail, or unknown key: keep the wire description verbatim.
                _ => description ?? string.Empty
            };
        }

        var trimmed = description?.Trim() ?? string.Empty;
        if (optionId == "operation" && scope == "operation"
            && (trimmed.Length == 0 || trimmed == OperationScopeZh || trimmed == OperationScopeEn))
        {
            return Loc.T("Chat.Approval.OperationDescription");
        }

        if (optionId == "native-session" && scope == "native_session")
        {
            if (TryExtractBetween(trimmed, NativeSessionZhPrefix, NativeSessionZhSuffix, out var zhHarness))
            {
                return Loc.F("Chat.Approval.NativeSessionDescription", zhHarness);
            }

            if (TryExtractBetween(trimmed, NativeSessionEnPrefix, NativeSessionEnSuffix, out var enHarness))
            {
                return Loc.F("Chat.Approval.NativeSessionDescription", enHarness);
            }

            if (TryExtractBetween(trimmed, ClaudeExactBashZhPrefix, ClaudeExactBashZhSuffix, out var zhCmd))
            {
                return Loc.F("Chat.Approval.ClaudeExactBashDescription", zhCmd);
            }

            if (TryExtractBetween(trimmed, ClaudeExactBashEnPrefix, ClaudeExactBashEnSuffix, out var enCmd))
            {
                return Loc.F("Chat.Approval.ClaudeExactBashDescription", enCmd);
            }
        }

        return description ?? string.Empty;
    }

    private static bool TryExtractBetween(string text, string prefix, string suffix, out string middle)
    {
        if (text.StartsWith(prefix, StringComparison.Ordinal)
            && text.EndsWith(suffix, StringComparison.Ordinal)
            && text.Length > prefix.Length + suffix.Length)
        {
            middle = text[prefix.Length..^suffix.Length];
            return middle.Length > 0;
        }

        middle = string.Empty;
        return false;
    }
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
        ObserveLanguage();
    }

    public Guid InteractionId { get; }

    /// <summary>Radio group name, so single-choice options of different cards never interact.</summary>
    public string ChoiceGroup => InteractionId.ToString("N");

    public Guid MessageId { get; }

    public MemberViewModel? Requester { get; }

    /// <summary>The message text, shown until the card itself has been read.</summary>
    public string FallbackTitle { get; }

    public DateTimeOffset CreatedAt { get; }

    public string RequesterName => Requester?.Name ?? Loc.T("Ui.0046");

    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");

    public bool IsLoaded => view is not null;

    public int Version => view?.Version ?? 0;

    public DateTimeOffset? ExpiresAt => view?.ExpiresAt;

    public string Kind => view?.Kind ?? string.Empty;

    public string Title => ResolveTitle();

    public string? Body => ResolveBody();

    private string ResolveTitle()
    {
        if (view is null) return FallbackTitle;
        if (IsToolApproval)
        {
            if (view.Action?.TitleHarness is { Length: > 0 } harness && !string.IsNullOrWhiteSpace(harness))
            {
                return Loc.F("Chat.Approval.TitleFormat", harness.Trim());
            }

            if (TryExtractToolApprovalTitleHarness(view.Title, out var fallbackHarness))
            {
                return Loc.F("Chat.Approval.TitleFormat", fallbackHarness);
            }
        }

        return view.Title;
    }

    private string? ResolveBody()
    {
        if (view is null) return null;
        if (!IsToolApproval) return view.Body;
        return LocalizeToolApprovalBody(view.Body, view.Action?.ApprovalBody, view.Action?.TitleHarness ?? RequesterName);
    }

    private static bool TryExtractToolApprovalTitleHarness(string? title, out string harness)
    {
        harness = string.Empty;
        if (string.IsNullOrWhiteSpace(title)) return false;
        var trimmed = title.Trim();
        const string zhSuffix = " 工具审批";
        const string enSuffix = " tool approval";
        if (trimmed.EndsWith(zhSuffix, StringComparison.Ordinal) && trimmed.Length > zhSuffix.Length)
        {
            harness = trimmed[..^zhSuffix.Length].Trim();
            return harness.Length > 0;
        }
        if (trimmed.EndsWith(enSuffix, StringComparison.Ordinal) && trimmed.Length > enSuffix.Length)
        {
            harness = trimmed[..^enSuffix.Length].Trim();
            return harness.Length > 0;
        }
        return false;
    }

    private enum ApprovalBodyParagraphKind
    {
        Custom,
        Subagent,
        ForcePrompt,
        MissingDescription,
        ApprovalMode
    }

    internal static string? LocalizeToolApprovalBody(string? rawBody, InteractionApprovalBodyMetadata? metadata, string? fallbackHarness)
    {
        var rawParagraphs = string.IsNullOrWhiteSpace(rawBody)
            ? []
            : rawBody.Split(["\r\n\r\n", "\n\n"], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();

        if (metadata is not null)
        {
            var modeText = metadata.ApprovalMode?.Trim() switch
            {
                "operation" => Loc.T("Chat.Approval.Body.ModeOperation"),
                "steer_cancelled" => Loc.T("Chat.Approval.Body.ModeSteerCancelled"),
                "native_session" => Loc.T("Chat.Approval.Body.ModeNativeSession"),
                "once_only" => Loc.T("Chat.Approval.Body.ModeOnceOnly"),
                _ => null
            };

            var harnessName = !string.IsNullOrWhiteSpace(metadata.HarnessName)
                ? metadata.HarnessName.Trim()
                : (!string.IsNullOrWhiteSpace(fallbackHarness) ? fallbackHarness.Trim() : Loc.T("Ui.0046"));

            var prefix = new List<string>();
            var middle = new List<string>();
            var preservedModes = new List<string>();

            if (metadata.IsBackgroundSubagent) prefix.Add(Loc.T("Chat.Approval.Body.Subagent"));
            if (metadata.ForcePrompt) prefix.Add(Loc.T("Chat.Approval.Body.ForcePrompt"));

            foreach (var paragraph in rawParagraphs)
            {
                var kind = ClassifyApprovalSystemParagraph(paragraph, out _);
                switch (kind)
                {
                    case ApprovalBodyParagraphKind.Subagent:
                        if (!metadata.IsBackgroundSubagent) middle.Add(paragraph);
                        break;
                    case ApprovalBodyParagraphKind.ForcePrompt:
                        if (!metadata.ForcePrompt) middle.Add(paragraph);
                        break;
                    case ApprovalBodyParagraphKind.MissingDescription:
                        if (!metadata.MissingDescription) middle.Add(paragraph);
                        break;
                    case ApprovalBodyParagraphKind.ApprovalMode:
                        // Unknown or omitted ApprovalMode: never drop the original scope paragraph.
                        if (modeText is null) preservedModes.Add(paragraph);
                        break;
                    default:
                        middle.Add(paragraph);
                        break;
                }
            }

            if (metadata.MissingDescription)
            {
                middle.Add(Loc.F("Chat.Approval.Body.MissingDescription", harnessName));
            }

            var result = new List<string>(prefix.Count + middle.Count + (modeText is not null ? 1 : preservedModes.Count));
            result.AddRange(prefix);
            result.AddRange(middle);
            if (modeText is not null) result.Add(modeText);
            else result.AddRange(preservedModes);

            return result.Count > 0 ? string.Join("\n\n", result) : rawBody;
        }

        if (rawParagraphs.Length == 0) return rawBody;
        var anyTranslated = false;
        var translated = new List<string>(rawParagraphs.Length);
        foreach (var paragraph in rawParagraphs)
        {
            if (ClassifyApprovalSystemParagraph(paragraph, out var localized) != ApprovalBodyParagraphKind.Custom)
            {
                translated.Add(localized);
                anyTranslated = true;
            }
            else
            {
                translated.Add(paragraph);
            }
        }
        return anyTranslated ? string.Join("\n\n", translated) : rawBody;
    }

    private static ApprovalBodyParagraphKind ClassifyApprovalSystemParagraph(string paragraph, out string localized)
    {
        const string subagentZh = "后台子代理正在请求工具审批。此请求按当前原生会话处理，不继承主回合的操作授权。";
        const string subagentEn = "A background subagent requested tool approval. Handled in the current native session without inheriting main-turn operation grants.";
        const string forcePromptZh = "原生权限规则要求人工确认；已有操作授权不适用于此请求，只能批准这一次。";
        const string forcePromptEn = "Native permission rules require manual confirmation; existing operation grants do not apply, so only this request can be approved once.";
        const string missingDescZhSuffix = " 未提供可展示的审批说明，可展开查看命令。";
        const string missingDescEnSuffix = " provided no summary; expand details to inspect the command.";
        const string modeOpZh = "可批准本次操作中的后续命令，也可仅批准这一次。操作授权不跨消息或会话。";
        const string modeOpEn = "You can approve subsequent commands for this turn or allow this request once. Operation grants never cross messages or sessions.";
        const string modeSteerZh = "插入的新消息已结束此前的操作授权；新的操作范围尚未建立，本条请求只能单独批准，后续命令可在新的操作范围内重新选择。";
        const string modeSteerEn = "A steering message ended the prior operation grant; a new scope is not open yet, so only this request can be approved individually.";
        const string modeSessionZh = "可批准这一次，或在原生会话范围内记住批准。";
        const string modeSessionEn = "Approve this request once, or remember approval for this native session.";
        const string modeOnceZh = "仅批准这次原生操作；原生端未提供已验证的会话范围选项。";
        const string modeOnceEn = "Approve this native operation once; no verified session-scope option was provided.";

        if (paragraph is subagentZh or subagentEn) { localized = Loc.T("Chat.Approval.Body.Subagent"); return ApprovalBodyParagraphKind.Subagent; }
        if (paragraph is forcePromptZh or forcePromptEn) { localized = Loc.T("Chat.Approval.Body.ForcePrompt"); return ApprovalBodyParagraphKind.ForcePrompt; }
        if (paragraph is modeOpZh or modeOpEn) { localized = Loc.T("Chat.Approval.Body.ModeOperation"); return ApprovalBodyParagraphKind.ApprovalMode; }
        if (paragraph is modeSteerZh or modeSteerEn) { localized = Loc.T("Chat.Approval.Body.ModeSteerCancelled"); return ApprovalBodyParagraphKind.ApprovalMode; }
        if (paragraph is modeSessionZh or modeSessionEn) { localized = Loc.T("Chat.Approval.Body.ModeNativeSession"); return ApprovalBodyParagraphKind.ApprovalMode; }
        if (paragraph is modeOnceZh or modeOnceEn) { localized = Loc.T("Chat.Approval.Body.ModeOnceOnly"); return ApprovalBodyParagraphKind.ApprovalMode; }
        if (paragraph.EndsWith(missingDescZhSuffix, StringComparison.Ordinal) && paragraph.Length > missingDescZhSuffix.Length)
        {
            localized = Loc.F("Chat.Approval.Body.MissingDescription", paragraph[..^missingDescZhSuffix.Length].Trim());
            return ApprovalBodyParagraphKind.MissingDescription;
        }
        if (paragraph.EndsWith(missingDescEnSuffix, StringComparison.Ordinal) && paragraph.Length > missingDescEnSuffix.Length)
        {
            localized = Loc.F("Chat.Approval.Body.MissingDescription", paragraph[..^missingDescEnSuffix.Length].Trim());
            return ApprovalBodyParagraphKind.MissingDescription;
        }

        localized = paragraph;
        return ApprovalBodyParagraphKind.Custom;
    }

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
        InteractionKinds.ToolApproval => HasOperationOption || HasApprovalOptions ? Loc.T("Chat.0211") : Loc.T("Chat.0212"),
        InteractionKinds.Confirm => Loc.T("Chat.0213"),
        InteractionKinds.SingleChoice => Loc.T("Chat.0214"),
        InteractionKinds.MultiChoice => SelectionRange,
        InteractionKinds.OrderedMultiChoice => OrderedSelectionRange,
        InteractionKinds.MultiStep => StepProgressText,
        InteractionKinds.Text => Loc.T("Chat.0215"),
        InteractionKinds.TaskAcceptance => Loc.T("Chat.0216"),
        _ => Loc.T("Chat.0217")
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
        InteractionKinds.ToolApproval => Loc.T("Chat.0218"),
        InteractionKinds.Confirm => Loc.T("Chat.0219"),
        InteractionKinds.SingleChoice => Loc.T("Chat.0220"),
        InteractionKinds.MultiChoice => Loc.T("Chat.0221"),
        InteractionKinds.OrderedMultiChoice => Loc.T("Chat.0222"),
        InteractionKinds.MultiStep => Loc.T("Chat.0223"),
        InteractionKinds.Text => Loc.T("Chat.0224"),
        InteractionKinds.TaskAcceptance => Loc.T("Chat.0225"),
        _ => Loc.T("Chat.0226")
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
    public string OnceApprovalLabel => HasOperationOption ? Loc.T("Chat.0227") : Loc.T("Chat.0228");
    public string OnceApprovalAccessibleText => HasOperationOption ? Loc.T("Chat.0229") : Loc.T("Chat.0230");
    public string OperationApprovalAccessibleText => Loc.F("Chat.0231", OperationScopeDescription);
    public string OperationScopeDescription => OperationOption is { } option
        ? InteractionApprovalOptionViewModel.LocalizeDescription(option.OptionId, option.Scope, option.Description, option.DescriptionKey, option.DescriptionDetail)
        : Loc.T("Chat.0232");
    public bool HasOperationNotice => IsToolApproval && view?.Operation is not null;
    public string OperationStateText => view?.Operation?.State switch
    {
        "pending" => Loc.T("Chat.0233"),
        "active" => Loc.T("Chat.0234"),
        "not_granted" => Loc.T("Chat.0235"),
        "completed" => Loc.T("Chat.0236"),
        "cancelled" => Loc.T("Chat.0237"),
        "failed" => Loc.T("Chat.0238"),
        "revoked" => Loc.T("Chat.0239"),
        "expired" => Loc.T("Chat.0240"),
        _ => Loc.T("Chat.0241")
    };
    public string OperationStepsText => Loc.F("Chat.0242", view?.Operation?.ApprovedSteps ?? 0);
    public string OperationLifetimeNotice => Loc.T("Chat.0243")
        + (view?.Operation?.ExpiresAt is { } expiry ? Loc.F("Chat.0244", expiry.ToLocalTime()) : string.Empty);
    public bool ShowsRevokeOperationAction => revokeOperation is not null && HasOperationApproval && view?.Operation?.State == "active";
    public bool CanRevokeOperation => canInteract() && ShowsRevokeOperationAction && !IsBusy;
    public bool HasOperationApproval => IsToolApproval && view?.Operation is not null
        && view.Response is { Decision: InteractionDecisions.Approve, ApprovalOptionId: { } id }
        && view.ApprovalOptions.Any(option => option.OptionId == id && option.Scope == "operation");

    public string ApprovalNote => HasOperationOption
        ? Loc.T("Chat.0245")
        : HasApprovalOptions
        ? Loc.T("Chat.0246")
        : Loc.T("Chat.0247");

    public bool HasSessionApproval => IsToolApproval && view?.Response is { Decision: InteractionDecisions.Approve, ApprovalOptionId: { } id }
        && view.ApprovalOptions.Any(option => option.OptionId == id && option.Scope == "native_session");

    public string? SelectedApprovalDescription => HasSessionApproval
        && view!.ApprovalOptions.FirstOrDefault(option => option.OptionId == view.Response!.ApprovalOptionId) is { } selected
        ? InteractionApprovalOptionViewModel.LocalizeDescription(selected.OptionId, selected.Scope, selected.Description, selected.DescriptionKey, selected.DescriptionDetail)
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
                    return Loc.T("Chat.0248");
                if (!HasSameWorkspaceMember)
                    return Loc.T("Chat.0249");
                if (workspace.State == "failed")
                    return Loc.T("Chat.0250");
                return Loc.T("Chat.0251");
            }
            if (resetRequested) return Loc.T("Chat.0251");
            return view!.ApprovalSessionState switch
            {
                "current" => Loc.T("Chat.0252"),
                "ended" => Loc.T("Chat.0253"),
                _ => Loc.T("Chat.0254")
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
        ? Loc.F("Chat.0255", step.Index, Steps.Count, step.RequirementText)
        : Loc.T("Chat.0256");

    public bool CanGoPrevStep => IsMultiStep && CurrentStepIndex > 0;

    public bool CanGoNextStep => IsMultiStep && CurrentStepIndex >= 0 && CurrentStepIndex < Steps.Count - 1;

    public string NextStepLabel => CurrentStep is { Required: false, HasAnswer: false } ? Loc.T("Chat.0257") : Loc.T("Chat.0258");

    public bool ShowsSubmitButton => UsesSubmit && (!IsMultiStep || !CanGoNextStep || CanSubmit);

    public string? MultiStepValidationHint
    {
        get
        {
            if (!IsMultiStep || !IsPending || Steps.Count == 0 || CanSubmit) return null;
            var incomplete = Steps.FirstOrDefault(step => !step.IsSatisfied);
            if (incomplete is null) return null;
            return ReferenceEquals(incomplete, CurrentStep)
                ? Loc.F("Chat.0259", incomplete.Index, incomplete.Title)
                : Loc.F("Chat.0260", incomplete.Index, incomplete.Title);
        }
    }

    public ICommand PrevStepCommand { get; }
    public ICommand NextStepCommand { get; }
    public ICommand SelectStepCommand { get; }

    public string TextInputLabel => IsText ? Loc.T("Chat.0199") : Loc.T("Chat.0200");

    public string ActionTool => view?.Action?.Tool ?? string.Empty;
    public string ActionHeading => HasOperationNotice ? Loc.T("Chat.0261") : Loc.T("Chat.0262");
    public string ActionScopeHeading => HasOperationNotice ? Loc.T("Chat.0263") : Loc.T("Chat.0264");

    public string ActionSummary => view?.Action?.Summary ?? string.Empty;

    /// <summary>An unstated scope is said out loud rather than left blank.</summary>
    public string ActionScope => view?.Action?.Scope is { Length: > 0 } scope ? scope : Loc.T("Chat.0265");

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
    public string ActionDetailsLabel => IsCommandAction ? Loc.T("Chat.0266") : Loc.T("Chat.0267");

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
                return Loc.T("Common.Loading");
            }

            return view.State switch
            {
                InteractionStates.Pending => $"{(IsTaskAcceptance ? Loc.T("Chat.0268") : Loc.T("Chat.0269"))} · {ExpiryText}",
                InteractionStates.Answered when IsTaskAcceptance && view.Response?.Decision == InteractionDecisions.Approve => Loc.T("Chat.0270"),
                InteractionStates.Answered when IsTaskAcceptance && view.Response?.Decision == InteractionDecisions.Reject => Loc.T("Chat.0271"),
                InteractionStates.Answered => DeliveryText,
                _ => view.CloseReason switch
                {
                    // branch-sessions.md §6.4: a background branch session's card unanswered for 10 minutes is refused for you.
                    InteractionCloseReasons.Expired when view.CloseDetail == "background_timeout" => Loc.T("Chat.0272"),
                    InteractionCloseReasons.Expired => Loc.T("Chat.0273"),
                    InteractionCloseReasons.Withdrawn => view.CloseDetail is { Length: > 0 } reason ? Loc.F("Chat.0274", reason) : Loc.T("Chat.0275"),
                    InteractionCloseReasons.Superseded => Loc.T("Chat.0276"),
                    InteractionCloseReasons.TaskClosed => Loc.T("Chat.0277"),
                    InteractionCloseReasons.RunEnded => Loc.T("Chat.0278"),
                    InteractionCloseReasons.RequesterLeft => Loc.T("Chat.0279"),
                    InteractionCloseReasons.SessionChanged => Loc.T("Chat.0280"),
                    InteractionCloseReasons.ReceiverUnavailable => Loc.T("Chat.0281"),
                    _ => Loc.T("Decision.0012")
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
                    InteractionDecisions.Approve when IsTaskAcceptance => Loc.T("Chat.0282"),
                    InteractionDecisions.Reject when IsTaskAcceptance => Loc.T("Chat.0283"),
                    InteractionDecisions.Approve => response.ApprovalOptionId is { } id
                        ? (view.ApprovalOptions.FirstOrDefault(option => option.OptionId == id) is { } approvedOption
                            ? InteractionApprovalOptionViewModel.LocalizeLabel(approvedOption.OptionId, approvedOption.Scope, approvedOption.Label)
                            : Loc.T("Chat.0284"))
                        : Loc.T("Chat.0228"),
                    InteractionDecisions.Reject => Loc.T("Chat.0285"),
                    InteractionDecisions.Confirm => Loc.T("Chat.0286"),
                    InteractionDecisions.Decline => Loc.T("Chat.0287"),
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
                            InteractionDecisions.Confirm => Loc.T("Chat.0286"),
                            InteractionDecisions.Decline => Loc.T("Chat.0288"),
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

            return Loc.F("Chat.0289", response.AnsweredAt.ToLocalTime(), string.Join("，", parts));
        }
    }

    public bool HasAnswerSummary => AnswerSummary is not null;

    public bool CanSubmit => canInteract() && IsPending && !IsBusy && (IsText
        ? !string.IsNullOrWhiteSpace(AnswerText)
        : IsMultiStep
            ? Steps.Count > 0 && Steps.All(step => step.IsSatisfied)
            : IsChoice && SelectedCount >= MinSelections && SelectedCount <= MaxSelections);

    public bool CanDecide => canInteract() && IsPending && !IsBusy && (IsToolApproval || IsConfirm);

    public override string AccessibleText => Loc.F("Chat.0290", RequesterName, TimeText, Title, KindText, StatusText);

    public override bool CanReply => false;

    private int SelectedCount => Options.Count(option => option.IsSelected);

    private int MinSelections => IsSingleChoice ? 1 : view?.MinSelections ?? 1;

    private int MaxSelections => IsSingleChoice ? 1 : view?.MaxSelections ?? Math.Max(MinSelections, Options.Count);

    private string SelectionRange => MinSelections == MaxSelections
        ? Loc.F("Chat.0202", MinSelections)
        : Loc.F("Chat.0203", MinSelections, MaxSelections);

    private string OrderedSelectionRange => MinSelections == MaxSelections
        ? Loc.F("Chat.0204", MinSelections)
        : Loc.F("Chat.0205", MinSelections, MaxSelections);

    private string ExpiryText
    {
        get
        {
            var expires = view!.ExpiresAt.ToLocalTime();
            return expires.Date == DateTimeOffset.Now.Date ? Loc.F("Chat.0291", expires) : Loc.F("Chat.0292", expires);
        }
    }

    private string DeliveryText => view?.DeliveryState switch
    {
        InteractionDeliveryStates.PendingDelivery => Loc.T("Chat.0293"),
        InteractionDeliveryStates.Received => Loc.T("Chat.0294"),
        InteractionDeliveryStates.Applied => Loc.T("Chat.0295"),
        InteractionDeliveryStates.Failed => Loc.F("Chat.0296", Detail),
        InteractionDeliveryStates.Unsupported => Loc.F("Chat.0297", Detail),
        InteractionDeliveryStates.Unknown => Loc.F("Chat.0298", Detail),
        _ => Loc.T("Chat.0299")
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
                ? Loc.T("Chat.0300")
                : Loc.T("Chat.0301");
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
            Error = Loc.T("Chat.0302");
        }
        catch (Exception exception) { Error = UiError.From(exception).Message; }
        finally { IsBusy = false; }
    }
}
