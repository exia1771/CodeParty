using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

public enum SendState
{
    /// <summary>Came from the conversation history.</summary>
    Received,

    /// <summary>Shown locally, waiting for the service to confirm.</summary>
    Pending,

    Failed
}

public sealed class MessageItemViewModel : ChatItemViewModel
{
    private SendState sendState;
    private string? sendError;
    private Guid? workspaceRecoveryMembershipId;
    private Guid? workspaceRecoveryBranchId;
    private string? attachmentUploadStatus;
    private CancellationTokenSource? attachmentUploadCancellation;
    private LocalCommand? cancelAttachmentUploadCommand;
    private string? steeringStatus;
    private bool isGroupStart = true;
    private bool isCodeExpanded;
    private int? replyCount;
    private int newReplyCount;
    private Guid? messageId;
    private string? replyToText;
    private bool canJumpToReplyQuote;
    private MessageThoughtViewModel? thought;

    public MessageItemViewModel(MemberViewModel? author, string body, DateTimeOffset createdAt, SendState sendState = SendState.Received)
    {
        Author = author;
        Body = body;
        CreatedAt = createdAt;
        this.sendState = sendState;
        ClientMessageId = Guid.NewGuid();
        ToggleCodeCommand = new RelayCommand(() => IsCodeExpanded = !IsCodeExpanded);
    }

    /// <summary>Null means the local user.</summary>
    public MemberViewModel? Author { get; }

    public bool IsMine => Author is null;

    // Attention events must identify the message's actual branch, not whichever branch happens to be on screen.
    internal bool HasAttentionBranch { get; set; }
    internal Guid? AttentionBranchId { get; set; }
    private DateTimeOffset? serverCreatedAt;
    internal DateTimeOffset? ServerCreatedAt
    {
        get => serverCreatedAt;
        set
        {
            var previous = ChatTime;
            serverCreatedAt = value;
            if (ChatTime == previous) return;
            OnPropertyChanged(nameof(TimeText));
            OnPropertyChanged(nameof(ChatTime));
        }
    }
    internal DateTimeOffset ChatTime => ServerCreatedAt ?? CreatedAt;

    // The topic link is separate from the direct reply target.
    private MessageItemViewModel? chatRoot;
    public MessageItemViewModel? ChatRoot
    {
        get => chatRoot;
        internal set
        {
            if (!SetProperty(ref chatRoot, value)) return;
            OnPropertyChanged(nameof(ShowsChatRoot));
            OnPropertyChanged(nameof(ShowsReplyToText));
            OnPropertyChanged(nameof(HasMessageReferences));
            OnPropertyChanged(nameof(HasBubbleContent));
        }
    }
    public bool ShowsChatRoot => ChatRoot?.MessageId is not null;
    public bool ShowsReplyToText => !string.IsNullOrEmpty(ReplyToText)
        && (!ShowsChatRoot || ReplyToMessageId != ChatRoot?.MessageId);

    public override bool CanReply => true;

    /// <summary>Stored replies can themselves be answered, keeping the same topic root.</summary>
    public bool SupportsReply { get; init; } = true;

    /// <summary>Set on a reply: the thread's root message.</summary>
    public Guid? ParentMessageId { get; init; }

    /// <summary>
    /// Inside a thread: the direct message this reply answers (including the thread root when directly replying
    /// to it). Null only when the service has no recorded direct target (e.g. legacy rows before reply_to_message_id).
    /// </summary>
    public Guid? ReplyToMessageId { get; init; }

    /// <summary>Stable target ID jumped to when clicking the flat reply quote bar; null when no direct target was recorded.</summary>
    public Guid? QuoteJumpTargetId => ReplyToMessageId;

    /// <summary>Exact number of replies when known (the thread was read in full); null = unknown, never shown as 0.</summary>
    public int? ReplyCount
    {
        get => replyCount;
        set
        {
            if (SetProperty(ref replyCount, value))
            {
                OnThreadChanged();
            }
        }
    }

    /// <summary>Replies seen arriving in this session while the total is unknown.</summary>
    public int NewReplyCount
    {
        get => newReplyCount;
        set
        {
            if (SetProperty(ref newReplyCount, value))
            {
                OnThreadChanged();
            }
        }
    }

    /// <summary>"3 条回复" under the bubble; "2 条新回复" when only this session's replies are known.</summary>
    public string? ThreadSummary => ReplyCount is > 0 and var total
        ? Loc.F("Chat.0318", total)
        : NewReplyCount > 0 ? Loc.F("Chat.0319", NewReplyCount) : null;

    public bool HasThread => ThreadSummary is not null;

    private ThreadViewModel? inlineThread;
    private bool isBodyExpanded;
    private bool isThreadFolded;

    /// <summary>
    /// The thread opened under this message in the timeline (2026-11-02: replies are shown as indented bubbles
    /// under the root instead of a side panel). Set by the group when its open thread changes; null = folded.
    /// </summary>
    public ThreadViewModel? InlineThread
    {
        get => inlineThread;
        set
        {
            if (ReferenceEquals(inlineThread, value)) return;
            if (inlineThread is not null) inlineThread.PropertyChanged -= OnInlineThreadChanged;
            inlineThread = value;
            if (inlineThread is not null) inlineThread.PropertyChanged += OnInlineThreadChanged;
            isThreadFolded = false;
            OnPropertyChanged();
            OnThreadChanged();
        }
    }

    public bool IsThreadFolded
    {
        get => isThreadFolded;
        set { if (SetProperty(ref isThreadFolded, value)) OnThreadChanged(); }
    }

    public bool IsThreadExpanded => InlineThread is not null && !IsThreadFolded;

    public bool ShowsThreadToggle => HasThread || InlineThread?.HasReplies == true;

    /// <summary>The indented reply area shows when there are replies to unfold, or the thread is open.</summary>
    public bool ShowsThreadArea => ShowsThreadToggle || InlineThread is { IsLoading: true } or { Error: not null };

    public string ThreadToggleText => IsThreadFolded && InlineThread?.HasFailedReplies == true ? Loc.T("Chat.0320")
        : IsThreadExpanded ? Loc.T("Chat.0321") : ThreadSummary ?? Loc.T("Chat.0322");

    private void OnInlineThreadChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ThreadViewModel.IsLoading) or nameof(ThreadViewModel.Error)
            or nameof(ThreadViewModel.HasReplies) or nameof(ThreadViewModel.HasFailedReplies)) OnThreadChanged();
    }

    /// <summary>Long bubbles are clamped to a fixed height; the reader opens one on purpose. Kept here so it survives recycling.</summary>
    public bool IsBodyExpanded
    {
        get => isBodyExpanded;
        set => SetProperty(ref isBodyExpanded, value);
    }

    /// <summary>A reply shown inside a thread.</summary>
    public bool IsReply => ParentMessageId is not null;

    /// <summary>"回复" in the menu: roots open their thread, stored replies are answered inside the same thread (no nesting).</summary>
    public bool ShowsReplyAction => SupportsReply || (IsReply && IsStored);

    public string AuthorName => Author?.Name ?? Loc.T("Shell.0003");

    public string? AuthorConnectorName { get; init; }

    /// <summary>Stable local identity; a retry reuses it so the service can de-duplicate.</summary>
    public Guid ClientMessageId { get; }

    /// <summary>Service id once stored; events and pages are merged by it.</summary>
    public Guid? MessageId
    {
        get => messageId;
        set
        {
            if (SetProperty(ref messageId, value))
            {
                OnPropertyChanged(nameof(IsStored));
                OnPropertyChanged(nameof(ShowsReplyAction));
            }
        }
    }

    /// <summary>Stored on the service, so it can be answered or quoted.</summary>
    public bool IsStored => MessageId is not null;

    /// <summary>Members mentioned with @name, resolved when the message was written.</summary>
    internal IReadOnlyList<RequestRouteModelOverrideCommand>? NewBranchModels { get; init; }

    public IReadOnlyList<Guid> MentionIds { get; init; } = [];

    public string Body { get; }

    // Keep the transport body intact for copying, mentions, retries and re-quoting.
    private (IReadOnlyList<ComposerQuoteViewModel> Quotes, string Text)? presentation;
    private (IReadOnlyList<ComposerQuoteViewModel> Quotes, string Text) Presentation =>
        presentation ??= ComposerDraftBody is not null
            ? (ComposerQuotes, ComposerDraftBody)
            : IsMine && MessageId is not null && SendState == SendState.Received
                ? ComposerQuoteViewModel.RestoreDisplay(Body)
                : ([], Body);

    public IReadOnlyList<ComposerQuoteViewModel> DisplayQuotes => Presentation.Quotes;
    public string DisplayBody => Presentation.Text;
    public bool HasDisplayBody => DisplayBody.Length > 0;
    public string PreviewLine => HasDisplayBody
        ? DisplayBody == Body ? BodyLine : OneLine(DisplayBody)
        : DisplayQuotes.FirstOrDefault()?.PreviewText ?? ListAttachmentText ?? Loc.T("Chat.0063");

    /// <summary>Single-line trajectory preview: prefers text/quote, then attachment counts, code snippet, or generic message fallback.</summary>
    public string ListPreviewLine
    {
        get
        {
            if (HasDisplayBody)
            {
                var line = DisplayBody == Body ? BodyLine : OneLine(DisplayBody);
                if (!string.IsNullOrWhiteSpace(line)) return line;
            }
            if (!string.IsNullOrWhiteSpace(BodyLine)) return BodyLine;
            if (DisplayQuotes.FirstOrDefault()?.PreviewText is { Length: > 0 } quote && !string.IsNullOrWhiteSpace(quote))
                return quote;
            if (ListAttachmentText is { Length: > 0 } attachments) return attachments;
            if (HasCode) return Loc.F("Chat.List.CodeSnippet", CodeLineCount);
            return Loc.T("Chat.List.Messages");
        }
    }

    /// <summary>Shows the right-side attachment count only when the left preview already displays body/quote text.</summary>
    public bool ShowListAttachmentMeta => HasAttachments
        && (!string.IsNullOrWhiteSpace(HasDisplayBody ? (DisplayBody == Body ? BodyLine : OneLine(DisplayBody)) : BodyLine)
            || DisplayQuotes.Any(q => !string.IsNullOrWhiteSpace(q.PreviewText)));

    /// <summary>
    /// The body on one line (line breaks and runs of spaces collapsed) for one-line previews such as the pinned reply
    /// card. A TextBlock with NoWrap still breaks at "\n"; 2026-11-08 Exia：“这个回复悬浮框太大了，只需要显示一行就够了”.
    /// </summary>
    public string BodyLine => bodyLine ??= OneLine(Body);
    private string? bodyLine;

    internal static string OneLine(string text)
    {
        var builder = new System.Text.StringBuilder(Math.Min(text.Length, 240));
        var space = false;
        foreach (var ch in text)
        {
            if (builder.Length >= 240) break; // the card trims with an ellipsis long before this
            if (char.IsWhiteSpace(ch))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space) builder.Append(' ');
            space = false;
            builder.Append(ch);
        }
        return builder.ToString();
    }

    /// <summary>False for an image-only message, so the bubble shows no empty text line.</summary>
    public bool HasBody => Body.Length > 0;

    private IReadOnlyList<MessageAttachmentViewModel>? bubbleAttachments;
    private IReadOnlyList<MessageAttachmentViewModel>? webAttachments;
    private IReadOnlyList<MessageAttachmentViewModel>? listImageAttachments;
    private IReadOnlyList<MessageAttachmentViewModel>? listFileAttachments;
    private bool showOwnerName = true;

    /// <summary>Images and files the service stored with the message, in order (acp-participation §16).</summary>
    public IReadOnlyList<MessageAttachmentViewModel> Attachments { get; init; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Suppresses repeated consecutive friend names in trajectory rows.</summary>
    public bool ShowOwnerName
    {
        get => showOwnerName;
        internal set => SetProperty(ref showOwnerName, value);
    }

    /// <summary>Friend-authored sent message highlighted as a key result row in trajectory view.</summary>
    public bool IsKeyResult => !IsMine && !IsFailed;

    /// <summary>Image attachments for the trajectory row's right-side compact icon and hover preview.</summary>
    public IReadOnlyList<MessageAttachmentViewModel> ListImageAttachments =>
        listImageAttachments ??= Attachments.Where(attachment => attachment.IsImage).ToArray();

    /// <summary>Non-image file/artifact attachments for the trajectory row's right-side compact icon.</summary>
    public IReadOnlyList<MessageAttachmentViewModel> ListFileAttachments =>
        listFileAttachments ??= Attachments.Where(attachment => !attachment.IsImage).ToArray();

    public int ListImageAttachmentCount => ListImageAttachments.Count;

    public bool HasListImageAttachments => ListImageAttachments.Count > 0;

    public int ListFileAttachmentCount => ListFileAttachments.Count;

    public bool HasListFileAttachments => ListFileAttachments.Count > 0;

    public string ListFileBadgeText => ListFileAttachments.Count == 1
        ? ListFileAttachments[0].Name
        : ListFileAttachments.Count.ToString();

    public IReadOnlyList<MessageAttachmentViewModel> ListImagePreviewStrip =>
        ListImageAttachments.Count <= 3 ? ListImageAttachments : ListImageAttachments.Take(3).ToArray();

    public string ListImagesPreviewCaption => Loc.F("Trace.Attachment.ImagesSummary", ListImageAttachmentCount);

    public string ListImagesNamesPreview => string.Join(" · ", ListImageAttachments.Take(4).Select(a => a.Name));

    public string ListFilesPreviewCaption => ListFileAttachmentCount == 1
        ? $"{ListFileAttachments[0].Name} · {Loc.T("Trace.Attachment.ClickToView")}"
        : Loc.F("Trace.Attachment.FilesSummary", ListFileAttachmentCount);

    public string ListFilesNamesPreview => string.Join(" · ", ListFileAttachments.Take(4).Select(a => a.Name));

    /// <summary>Compact list metadata: only counts, never attachment names or paths.</summary>
    public string? ListAttachmentText
    {
        get
        {
            if (!HasAttachments) return null;
            var images = ListImageAttachmentCount;
            var files = ListFileAttachmentCount;
            var parts = new List<string>(2);
            if (images > 0) parts.Add(Loc.F("Chat.0330", images));
            if (files > 0) parts.Add(Loc.F("Background.0003", files));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Non-web attachments (images and ordinary files) rendered inside the chat bubble.</summary>
    public IReadOnlyList<MessageAttachmentViewModel> BubbleAttachments =>
        bubbleAttachments ??= Attachments.Where(item => !item.IsWebPreviewable).ToArray();

    /// <summary>HTML and .hhweb preview attachments rendered outside the bubble as standalone collapsible cards.</summary>
    public IReadOnlyList<MessageAttachmentViewModel> WebAttachments =>
        webAttachments ??= Attachments.Where(item => item.IsWebPreviewable).ToArray();

    public bool HasBubbleAttachments => BubbleAttachments.Count > 0;

    public bool HasWebAttachments => WebAttachments.Count > 0;

    public bool HasMessageReferences => ShowsChatRoot || !string.IsNullOrEmpty(ReplyToText) || DisplayQuotes.Count > 0
        || !string.IsNullOrEmpty(ContextBranchText) || HasExtensionReferences;

    /// <summary>False when a message only carries standalone HTML preview cards so no empty bubble frame is rendered.</summary>
    public bool HasBubbleContent => HasBody || HasCode || HasBubbleAttachments || ShowsChatRoot
        || !string.IsNullOrEmpty(ReplyToText) || !string.IsNullOrEmpty(ContextBranchText) || HasExtensionReferences;

    /// <summary>
    /// The user's snapshots, kept for retries with the same ids until the service confirms the message.
    /// </summary>
    public IReadOnlyList<OutgoingAttachment> Outgoing { get; set; } = [];

    /// <summary>Local-only draft text typed by the user (without formatted quote prefixes), kept for failure/conflict recovery.</summary>
    internal string? ComposerDraftBody { get; init; }

    /// <summary>Local-only pending quote cards attached when sending, kept for failure/conflict recovery; never sent on the wire.</summary>
    internal IReadOnlyList<ComposerQuoteViewModel> ComposerQuotes { get; init; } = [];

    /// <summary>The user's @branch chips sent with this message (context_branch_ids, in order); kept for retries and conflicts.</summary>
    public IReadOnlyList<Branches.BranchReferenceViewModel> ContextBranchReferences { get; init; } = [];

    /// <summary>context_branch_ids as sent or as the service returned them.</summary>
    public IReadOnlyList<Guid> ContextBranchIds
    {
        get => contextBranchIds ?? ContextBranchReferences.Select(reference => reference.BranchId).ToArray();
        set => contextBranchIds = value;
    }

    private IReadOnlyList<Guid>? contextBranchIds;
    private string? contextBranchText;

    /// <summary>"引用分支：「A」「B」" under the bubble; null without references.</summary>
    public string? ContextBranchText
    {
        get => contextBranchText ?? (ContextBranchReferences.Count > 0 ? Loc.T("Branch.0135") + string.Join("、", ContextBranchReferences.Select(reference => $"「{reference.Title}」")) : null);
        set
        {
            if (contextBranchText == value) return;
            contextBranchText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasMessageReferences));
            OnPropertyChanged(nameof(HasBubbleContent));
        }
    }

    private IReadOnlyList<ExtensionReferenceViewModel> extensionReferences = [];

    /// <summary>Structured @mcp / @skill snapshots attached to this message.</summary>
    public IReadOnlyList<ExtensionReferenceViewModel> ExtensionReferences
    {
        get => extensionReferences;
        set
        {
            extensionReferences = value ?? [];
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasExtensionReferences));
            OnPropertyChanged(nameof(ExtensionMentionsText));
            OnPropertyChanged(nameof(HasMessageReferences));
            OnPropertyChanged(nameof(HasBubbleContent));
        }
    }

    public bool HasExtensionReferences => extensionReferences.Count > 0;

    public string? ExtensionMentionsText => extensionReferences.Count == 0
        ? null
        : Loc.T("Chat.0323") + string.Join(" · ", extensionReferences.Select(item => $"{item.KindLabel}「{item.DisplayName}」"));

    /// <summary>The branch the user saw when composing (expected_branch_id); captured at the first delivery and reused by retries.</summary>
    public Guid? ExpectedBranchId { get; set; }

    public DateTimeOffset CreatedAt { get; }

    public string TimeText => ChatTime.ToLocalTime().ToString("HH:mm");

    public bool CanJumpToReplyQuote
    {
        get => canJumpToReplyQuote;
        internal set => SetProperty(ref canJumpToReplyQuote, value);
    }

    /// <summary>"回复 名字：开头…" above the bubble; filled in later when the answered reply loads.</summary>
    public string? ReplyToText
    {
        get => replyToText;
        set
        {
            if (SetProperty(ref replyToText, value))
            {
                OnPropertyChanged(nameof(ShowsReplyToText));
                OnPropertyChanged(nameof(HasMessageReferences));
                OnPropertyChanged(nameof(HasBubbleContent));
            }
        }
    }

    /// <summary>Legacy historical thought metadata; chat no longer renders or loads it.</summary>
    public MessageThoughtViewModel? Thought
    {
        get => thought;
        set
        {
            if (SetProperty(ref thought, value))
            {
                OnPropertyChanged(nameof(HasThought));
                OnPropertyChanged(nameof(AccessibleText));
            }
        }
    }

    public bool HasThought => Thought is not null;

    public string? CodeBlock { get; init; }

    public string? CodeLanguage { get; init; }

    public bool HasCode => CodeBlock is not null;

    public int CodeLineCount => CodeBlock?.Split('\n').Length ?? 0;

    public bool IsCodeLong => CodeLineCount > 6;

    public bool IsCodeExpanded
    {
        get => isCodeExpanded;
        set
        {
            if (SetProperty(ref isCodeExpanded, value))
            {
                OnPropertyChanged(nameof(CodeToggleText));
            }
        }
    }

    public string CodeToggleText => IsCodeExpanded ? Loc.T("Chat.0324") : Loc.F("Chat.0325", CodeLineCount);

    public ICommand ToggleCodeCommand { get; }

    public ICommand? RetryCommand { get; set; }

    public ICommand CancelAttachmentUploadCommand => cancelAttachmentUploadCommand ??= new LocalCommand(
        () =>
        {
            attachmentUploadCancellation?.Cancel();
            OnPropertyChanged(nameof(CanCancelAttachmentUpload));
            cancelAttachmentUploadCommand?.RaiseCanExecuteChanged();
        },
        () => CanCancelAttachmentUpload);

    public bool CanCancelAttachmentUpload => attachmentUploadCancellation is { IsCancellationRequested: false };

    internal bool? UseAttachmentStaging { get; set; }
    internal Guid? AttachmentUploadId { get; set; }
    internal bool AttachmentCommitStarted { get; set; }
    internal bool AttachmentCommitUnconfirmed { get; set; }

    internal void SetAttachmentUploadStatus(string? status, CancellationTokenSource? cancellation)
    {
        if (SetProperty(ref attachmentUploadStatus, status, nameof(StatusText)))
            OnPropertyChanged(nameof(AccessibleText));
        if (ReferenceEquals(attachmentUploadCancellation, cancellation)) return;
        attachmentUploadCancellation = cancellation;
        OnPropertyChanged(nameof(CanCancelAttachmentUpload));
        cancelAttachmentUploadCommand?.RaiseCanExecuteChanged();
    }

    /// <summary>First message of a run from the same author shows avatar and name.</summary>
    public bool IsGroupStart
    {
        get => isGroupStart;
        set => SetProperty(ref isGroupStart, value);
    }

    public SendState SendState
    {
        get => sendState;
        set
        {
            if (SetProperty(ref sendState, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(AccessibleText));
                OnPropertyChanged(nameof(IsFailed));
                OnPropertyChanged(nameof(IsPending));
            }
        }
    }

    /// <summary>Why the last attempt failed, worded for people.</summary>
    public string? SendError
    {
        get => sendError;
        set
        {
            if (SetProperty(ref sendError, value))
            {
                OnPropertyChanged(nameof(StatusText));
            }
        }
    }

    public bool IsFailed => SendState == SendState.Failed;

    public bool IsPending => SendState == SendState.Pending;

    public Guid? WorkspaceRecoveryMembershipId => workspaceRecoveryMembershipId;

    public Guid? WorkspaceRecoveryBranchId => workspaceRecoveryBranchId;

    public bool HasWorkspaceRecovery => workspaceRecoveryMembershipId is not null;

    internal void SetWorkspaceRecovery(Guid? membershipId, Guid? branchId)
    {
        var changed = SetProperty(ref workspaceRecoveryMembershipId, membershipId, nameof(WorkspaceRecoveryMembershipId));
        if (SetProperty(ref workspaceRecoveryBranchId, branchId, nameof(WorkspaceRecoveryBranchId)) || changed)
        {
            OnPropertyChanged(nameof(HasWorkspaceRecovery));
        }
    }

    internal bool IsRecoveredToComposer { get; set; }
    internal bool IsFirstSideQuestion { get; init; }
    internal bool IsTimelineBuildAttached { get; set; }

    public string? SteeringStatus
    {
        get => steeringStatus;
        set
        {
            if (!SetProperty(ref steeringStatus, value)) return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(AccessibleText));
        }
    }

    public string? StatusText => SendState switch
    {
        SendState.Pending => attachmentUploadStatus ?? Loc.T("Chat.0326"),
        SendState.Failed => SendError is { } error ? Loc.F("Chat.0327", error) : Loc.T("Chat.0328"),
        _ => SteeringStatus
    };

    public override string AccessibleText
    {
        get
        {
            var author = AuthorConnectorName is { Length: > 0 } name ? Loc.F("Chat.0329", AuthorName, name) : AuthorName;
            var text = StatusText is null
                ? $"{author}，{TimeText}：{Body}"
                : $"{author}，{TimeText}，{StatusText}：{Body}";
            if (HasAttachments)
            {
                var images = Attachments.Count(attachment => attachment.IsImage);
                var files = Attachments.Count - images;
                text = Loc.F("Chat.0331", text, (images > 0 ? Loc.F("Chat.0330", images) : string.Empty), (images > 0 && files > 0 ? "、" : string.Empty), (files > 0 ? Loc.F("Background.0003", files) : string.Empty));
            }

            text = ThreadSummary is { } summary ? $"{text}，{summary}" : text;
            return text;
        }
    }

    private void OnThreadChanged()
    {
        OnPropertyChanged(nameof(ThreadSummary));
        OnPropertyChanged(nameof(HasThread));
        OnPropertyChanged(nameof(IsThreadExpanded));
        OnPropertyChanged(nameof(ShowsThreadToggle));
        OnPropertyChanged(nameof(ShowsThreadArea));
        OnPropertyChanged(nameof(ThreadToggleText));
        OnPropertyChanged(nameof(AccessibleText));
    }
}
