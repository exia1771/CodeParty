using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels.Members;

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

    public override bool CanReply => true;

    /// <summary>Replies inside a thread cannot be replied to again (threads are one level deep).</summary>
    public bool SupportsReply { get; init; } = true;

    /// <summary>Set on a reply: the thread's root message.</summary>
    public Guid? ParentMessageId { get; init; }

    /// <summary>
    /// Inside a thread: the reply this one answers, when it is not the root. The service keeps the
    /// thread flat under the root and records this as reply_to_message_id.
    /// </summary>
    public Guid? ReplyToMessageId { get; init; }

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
        ? $"{total} 条回复"
        : NewReplyCount > 0 ? $"{NewReplyCount} 条新回复" : null;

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

    public string ThreadToggleText => IsThreadFolded && InlineThread?.HasFailedReplies == true ? "展开回复 · 发送失败"
        : IsThreadExpanded ? "收起回复" : ThreadSummary ?? "展开回复";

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

    public string AuthorName => Author?.Name ?? "我";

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
    public IReadOnlyList<Guid> MentionIds { get; init; } = [];

    public string Body { get; }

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

    /// <summary>Images and files the service stored with the message, in order (acp-participation §16).</summary>
    public IReadOnlyList<MessageAttachmentViewModel> Attachments { get; init; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>
    /// The user's snapshots, kept for retries with the same ids until the service confirms the message.
    /// </summary>
    public IReadOnlyList<OutgoingAttachment> Outgoing { get; set; } = [];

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
        get => contextBranchText ?? (ContextBranchReferences.Count > 0 ? "引用分支：" + string.Join("、", ContextBranchReferences.Select(reference => $"「{reference.Title}」")) : null);
        set
        {
            if (contextBranchText == value) return;
            contextBranchText = value;
            OnPropertyChanged();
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
        }
    }

    public bool HasExtensionReferences => extensionReferences.Count > 0;

    public string? ExtensionMentionsText => extensionReferences.Count == 0
        ? null
        : "扩展：" + string.Join(" · ", extensionReferences.Select(item => $"{item.KindLabel}「{item.DisplayName}」"));

    /// <summary>The branch the user saw when composing (expected_branch_id); captured at the first delivery and reused by retries.</summary>
    public Guid? ExpectedBranchId { get; set; }

    public DateTimeOffset CreatedAt { get; }

    public string TimeText => CreatedAt.ToLocalTime().ToString("HH:mm");

    /// <summary>"回复 名字：开头…" above the bubble; filled in later when the answered reply loads.</summary>
    public string? ReplyToText
    {
        get => replyToText;
        set => SetProperty(ref replyToText, value);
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

    public string CodeToggleText => IsCodeExpanded ? "收起" : $"展开全部 {CodeLineCount} 行";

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

    internal bool IsRecoveredToComposer { get; set; }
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
        SendState.Pending => attachmentUploadStatus ?? "发送中",
        SendState.Failed => SendError is { } error ? $"发送失败：{error}" : "发送失败，可以重试",
        _ => SteeringStatus
    };

    public override string AccessibleText
    {
        get
        {
            var author = AuthorConnectorName is { Length: > 0 } name ? $"{AuthorName}，接收端 {name}" : AuthorName;
            var text = StatusText is null
                ? $"{author}，{TimeText}：{Body}"
                : $"{author}，{TimeText}，{StatusText}：{Body}";
            if (HasAttachments)
            {
                var images = Attachments.Count(attachment => attachment.IsImage);
                var files = Attachments.Count - images;
                text = $"{text}，附 {(images > 0 ? $"{images} 张图片" : string.Empty)}{(images > 0 && files > 0 ? "、" : string.Empty)}{(files > 0 ? $"{files} 个文件" : string.Empty)}";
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
