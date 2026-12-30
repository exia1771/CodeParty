using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Input;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One open thread ("话题"): the root message, its replies (oldest first, older pages on demand) and a
/// composer whose messages go in as replies. The thread stays one level deep on screen, but a reply can
/// answer another reply: it is sent with that reply as its target and shows a "回复 名字：…" quote.
/// Content comes from the live connection, which also keeps it current.
/// </summary>
public sealed class ThreadViewModel : ObservableObject
{
    private readonly IMessageChannel channel;
    private readonly Func<string, IReadOnlyList<Guid>> resolveMentions;
    private readonly Func<bool> canSend;
    private Func<bool>? deliveryOwnerAttached;
    private Action<MessageItemViewModel>? restoreDetachedSend;
    private Action<MessageItemViewModel, MessageItemViewModel?>? restoreCanceledUpload;
    private readonly Action<Guid, Guid?, string?>? onWorkspaceSelectionRequired;
    private readonly Action<Guid, Guid?>? onWorkspaceDeliverySucceeded;
    private string draft = string.Empty;
    private bool isLoading = true;
    private string? error;
    private MessageItemViewModel? replyTarget;
    private ChatItemViewModel timelineRoot;
    private readonly HashSet<MessageItemViewModel> observedReplies = [];
    private readonly HashSet<MessageItemViewModel> failedReplies = [];
    private readonly Dictionary<Guid, MessageItemViewModel> replyById = [];
    private readonly HashSet<MessageItemViewModel> unconfirmedReplies = [];
    private readonly HashSet<Guid> contiguousReplyIds = [];

    public ThreadViewModel(MessageItemViewModel root, string groupName, IMessageChannel channel, Func<string, IReadOnlyList<Guid>> resolveMentions, Func<bool>? canSend = null,
        Action<Guid, Guid?, string?>? onWorkspaceSelectionRequired = null, Action<Guid, Guid?>? onWorkspaceDeliverySucceeded = null)
    {
        Root = root;
        timelineRoot = root;
        GroupName = groupName;
        this.channel = channel;
        this.resolveMentions = resolveMentions;
        this.canSend = canSend ?? (() => true);
        this.onWorkspaceSelectionRequired = onWorkspaceSelectionRequired;
        this.onWorkspaceDeliverySucceeded = onWorkspaceDeliverySucceeded;
        SendCommand = new RelayCommand(Send, () => this.canSend() && !string.IsNullOrWhiteSpace(Draft));

        // Only stored replies can be answered; the root is answered by replying without a target.
        ReplyToCommand = new RelayCommand(
            parameter => ReplyTarget = parameter as MessageItemViewModel,
            parameter => parameter is MessageItemViewModel { IsStored: true } reply && reply.MessageId != RootId);
        CancelReplyCommand = new RelayCommand(() => ReplyTarget = null);
        Replies.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                foreach (var message in observedReplies) message.PropertyChanged -= OnReplyChanged;
                observedReplies.Clear();
                failedReplies.Clear();
                replyById.Clear();
                unconfirmedReplies.Clear();
                contiguousReplyIds.Clear();
            }
            if (args.OldItems is not null)
                foreach (var message in args.OldItems.OfType<MessageItemViewModel>())
                {
                    if (observedReplies.Remove(message)) message.PropertyChanged -= OnReplyChanged;
                    failedReplies.Remove(message);
                    if (message.MessageId is { } oldId)
                    {
                        if (replyById.TryGetValue(oldId, out var existing) && ReferenceEquals(existing, message))
                            replyById.Remove(oldId);
                    }
                    else
                    {
                        unconfirmedReplies.Remove(message);
                    }
                }
            if (args.NewItems is not null)
                foreach (var message in args.NewItems.OfType<MessageItemViewModel>())
                {
                    if (observedReplies.Add(message)) message.PropertyChanged += OnReplyChanged;
                    if (message.IsFailed) failedReplies.Add(message);
                    if (message.MessageId is { } newId)
                    {
                        unconfirmedReplies.Remove(message);
                        replyById[newId] = message;
                    }
                    else
                    {
                        unconfirmedReplies.Add(message);
                    }
                }
            RaiseReplies();
        };
        PropertyChangedEventManager.AddHandler(Root, OnRootChanged, nameof(MessageItemViewModel.ThreadSummary));
    }

    public MessageItemViewModel Root { get; private set; }

    /// <summary>The outer timeline row, which may be a card owning this thread.</summary>
    public ChatItemViewModel TimelineRoot
    {
        get => timelineRoot;
        set
        {
            if (ReferenceEquals(timelineRoot, value)) return;
            var attached = ReferenceEquals(Root.InlineThread, this);
            if (attached && timelineRoot is not MessageItemViewModel) timelineRoot.RemoveCardThread(Root);
            SetProperty(ref timelineRoot, value);
            if (attached && timelineRoot is not MessageItemViewModel) timelineRoot.AddCardThread(Root);
        }
    }

    internal string? OlderCursor { get; set; }

    /// <summary>True when replies arrived while folded or after a refresh failure and must catch up on unfold.</summary>
    internal bool NeedsRefresh { get; set; }

    /// <summary>True when an out-of-order point lookup failed so later fast replies must not act as contiguous catchup anchors.</summary>
    internal bool HasGap { get; set; }

    internal bool HasStoredReplies => replyById.Count > 0;

    internal bool HasContiguousReplies => contiguousReplyIds.Count > 0;

    internal bool IsContiguous(Guid? messageId) => messageId is { } id && contiguousReplyIds.Contains(id);

    internal void SetContiguous(IEnumerable<Guid> messageIds)
    {
        contiguousReplyIds.Clear();
        contiguousReplyIds.UnionWith(messageIds);
        HasGap = false;
    }

    internal void MarkContiguous(IEnumerable<Guid> messageIds)
    {
        contiguousReplyIds.UnionWith(messageIds);
    }

    internal IReadOnlyCollection<MessageItemViewModel> UnconfirmedReplies => unconfirmedReplies;

    internal void Attach()
    {
        Root.InlineThread = this;
        if (TimelineRoot is not MessageItemViewModel) TimelineRoot.AddCardThread(Root);
    }

    internal void Detach()
    {
        if (TimelineRoot is not MessageItemViewModel) TimelineRoot.RemoveCardThread(Root);
        Root.InlineThread = null;
    }

    internal void RebindRoot(MessageItemViewModel root)
    {
        if (ReferenceEquals(Root, root)) return;
        var folded = Root.IsThreadFolded;
        PropertyChangedEventManager.RemoveHandler(Root, OnRootChanged, nameof(MessageItemViewModel.ThreadSummary));
        Detach();
        Root = root;
        PropertyChangedEventManager.AddHandler(Root, OnRootChanged, nameof(MessageItemViewModel.ThreadSummary));
        Attach();
        root.IsThreadFolded = folded;
        OnPropertyChanged(nameof(Root));
        OnPropertyChanged(nameof(CountText));
    }

    private void OnRootChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MessageItemViewModel.ThreadSummary)) OnPropertyChanged(nameof(CountText));
    }

    public bool HasReplies => observedReplies.Count > 0;

    public bool HasFailedReplies => failedReplies.Count > 0;

    private void OnReplyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not MessageItemViewModel message) return;
        if (args.PropertyName is nameof(MessageItemViewModel.MessageId) && message.MessageId is { } confirmedId)
        {
            unconfirmedReplies.Remove(message);
            replyById[confirmedId] = message;
        }
        else if (args.PropertyName is nameof(MessageItemViewModel.IsFailed))
        {
            if (message.IsFailed) failedReplies.Add(message);
            else failedReplies.Remove(message);
            RaiseReplies();
        }
    }

    private void RaiseReplies()
    {
        OnPropertyChanged(nameof(HasReplies));
        OnPropertyChanged(nameof(HasFailedReplies));
        OnPropertyChanged(nameof(IsEmpty));
    }

    internal event Action<MessageItemViewModel>? ReplyConfirmed;


    public Guid RootId => Root.MessageId!.Value;

    public string GroupName { get; }

    /// <summary>Replies, oldest first; the first item is the "加载更早的回复" edge once loaded.</summary>
    public ObservableCollection<ChatItemViewModel> Replies { get; } = [];

    /// <summary>
    /// Text set without key presses (UI Automation, i.e. speech and assistive tools) raises no input
    /// event, so the send button is re-checked here rather than waiting for the next keystroke.
    /// </summary>
    public string Draft
    {
        get => draft;
        set
        {
            if (SetProperty(ref draft, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsLoading
    {
        get => isLoading;
        set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    public string? Error
    {
        get => error;
        set => SetProperty(ref error, value);
    }

    public bool IsEmpty => !IsLoading && !HasReplies;

    /// <summary>"3 条回复" when the full count is known, otherwise just "回复".</summary>
    public string CountText => Root.ReplyCount is { } total ? Loc.F("Chat.0318", total) : Loc.T("Chat.0063");

    public ICommand SendCommand { get; }

    public ICommand ReplyToCommand { get; }

    public ICommand CancelReplyCommand { get; }

    /// <summary>The reply being answered; null answers the thread itself.</summary>
    public MessageItemViewModel? ReplyTarget
    {
        get => replyTarget;
        set
        {
            if (SetProperty(ref replyTarget, value))
            {
                OnPropertyChanged(nameof(ReplyPreview));
                OnPropertyChanged(nameof(ComposerHint));
            }
        }
    }

    public string? ReplyPreview => ReplyTarget is { } target ? QuoteOf(target) : null;

    public string ComposerHint => ReplyTarget is { } target ? Loc.F("Chat.0502", target.AuthorName) : Loc.T("Chat.0503");

    public string AccessibleName => Loc.F("Chat.0504", Root.AuthorName, Root.Body);

    /// <summary>True while older replies are being prepended into <see cref="Replies"/>.</summary>
    internal bool IsPrepending { get; private set; }

    /// <summary>Replaces the page, retaining local sends and concurrent arrivals that the read could have missed.</summary>
    public void Reset(HistoryEdgeViewModel edge, IEnumerable<MessageItemViewModel> replies, IReadOnlySet<Guid>? beforeRead = null)
    {
        edge.IsThreadEdge = true;
        var stored = replies.ToList();
        var storedIds = stored.Select(message => message.MessageId).OfType<Guid>().ToHashSet();
        var concurrent = Replies.OfType<MessageItemViewModel>().Where(message =>
            message.MessageId is not { } id || (beforeRead is not null && !beforeRead.Contains(id) && !storedIds.Contains(id))).ToList();
        var merged = stored
            .Select((message, index) => (Message: message, Order: 0, Index: index))
            .Concat(concurrent.Select((message, index) => (Message: message, Order: 1, Index: index)))
            .OrderBy(entry => entry.Message.CreatedAt)
            .ThenBy(entry => entry.Order)
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Message)
            .ToList();
        Replies.Clear();
        Replies.Add(edge);
        foreach (var reply in merged)
        {
            Append(reply);
        }

        // A target that is no longer listed (e.g. a fresh page) is dropped rather than answered blindly.
        if (ReplyTarget is { MessageId: { } targetId } && !IsShown(targetId))
        {
            ReplyTarget = null;
        }

        OnPropertyChanged(nameof(IsEmpty));
    }

    public void Append(MessageItemViewModel reply)
    {
        if (reply.MessageId is { } id && replyById.ContainsKey(id)) return;
        Quote(reply);
        if (Replies.LastOrDefault() is not MessageItemViewModel last || reply.CreatedAt >= last.CreatedAt)
        {
            reply.IsGroupStart = GroupViewModel.StartsGroup(Replies.LastOrDefault(), reply);
            Replies.Add(reply);
            OnPropertyChanged(nameof(IsEmpty));
            return;
        }

        var firstReplyIndex = Replies.Count > 0 && Replies[0] is HistoryEdgeViewModel ? 1 : 0;
        var insertAt = Replies.Count;
        while (insertAt > firstReplyIndex && Replies[insertAt - 1] is MessageItemViewModel prev && prev.CreatedAt > reply.CreatedAt)
            insertAt--;
        var before = insertAt > 0 ? Replies[insertAt - 1] : null;
        reply.IsGroupStart = GroupViewModel.StartsGroup(before, reply);
        Replies.Insert(insertAt, reply);
        if (insertAt + 1 < Replies.Count && Replies[insertAt + 1] is MessageItemViewModel after)
            after.IsGroupStart = GroupViewModel.StartsGroup(reply, after);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>Inserts older replies (oldest first) right after the edge.</summary>
    public void Prepend(IReadOnlyList<MessageItemViewModel> older)
    {
        IsPrepending = true;
        try
        {
            var insertAt = Replies.Count > 0 && Replies[0] is HistoryEdgeViewModel ? 1 : 0;
            ChatItemViewModel? previous = null;
            foreach (var reply in older)
            {
                reply.IsGroupStart = GroupViewModel.StartsGroup(previous, reply);
                Replies.Insert(insertAt++, reply);
                previous = reply;
            }

            if (insertAt < Replies.Count && Replies[insertAt] is MessageItemViewModel first)
            {
                first.IsGroupStart = GroupViewModel.StartsGroup(previous, first);
            }

            // Older pages may hold the replies that newer ones answered.
            foreach (var reply in Replies.OfType<MessageItemViewModel>())
            {
                Quote(reply);
            }

            OnPropertyChanged(nameof(IsEmpty));
        }
        finally
        {
            IsPrepending = false;
        }
    }

    public bool IsShown(Guid messageId) => replyById.ContainsKey(messageId);

    internal MessageItemViewModel? FindReply(Guid messageId) => replyById.GetValueOrDefault(messageId);

    private void Send()
    {
        if (!canSend() || string.IsNullOrWhiteSpace(Draft)) return;
        Send(Draft.Trim(), [], []);
    }

    internal void ConfigureDeliveryRecovery(Func<bool> isAttached, Action<MessageItemViewModel> restore,
        Action<MessageItemViewModel, MessageItemViewModel?> restoreCanceled)
    {
        deliveryOwnerAttached = isAttached;
        restoreDetachedSend = restore;
        restoreCanceledUpload = restoreCanceled;
    }

    internal void RecoverFailedSends()
    {
        if (restoreDetachedSend is null) return;
        foreach (var message in Replies.OfType<MessageItemViewModel>().Where(item => item.MessageId is null && item.IsFailed).ToArray())
            RestoreSend(message);
    }

    private void RestoreSend(MessageItemViewModel message)
    {
        Replies.Remove(message);
        restoreDetachedSend?.Invoke(message);
    }

    private void RestoreCanceledUpload(MessageItemViewModel message)
    {
        Replies.Remove(message);
        var target = (deliveryOwnerAttached?.Invoke() ?? false)
            ? Replies.OfType<MessageItemViewModel>().FirstOrDefault(reply => reply.MessageId == message.ReplyToMessageId && reply.IsStored) ?? Root
            : null;
        restoreCanceledUpload?.Invoke(message, target);
    }

    private async Task DeliverAsync(MessageItemViewModel message, bool openOnConfirmation)
    {
        await GroupViewModel.DeliverAsync(channel, message, Replies,
            onBranchConflict: restoreDetachedSend is null ? null : RestoreSend,
            isAttached: () => Replies.Contains(message) && (deliveryOwnerAttached?.Invoke() ?? true),
            onDetachedFailure: restoreDetachedSend is null ? null : RestoreSend,
            onRestoreDraft: restoreCanceledUpload is null ? null : RestoreCanceledUpload,
            onWorkspaceSelectionRequired: onWorkspaceSelectionRequired,
            onWorkspaceDeliverySucceeded: onWorkspaceDeliverySucceeded);
        if (openOnConfirmation && message.MessageId is not null && !message.IsFailed && Replies.Contains(message)
            && (deliveryOwnerAttached?.Invoke() ?? true))
        {
            Root.IsThreadFolded = false;
            ReplyConfirmed?.Invoke(message);
        }
    }

    /// <summary>Sends a reply with the main composer's text and its pictures / files.</summary>
    internal void Send(string text, IReadOnlyList<OutgoingAttachment> outgoing, IReadOnlyList<MessageAttachmentViewModel> shown,
        IReadOnlyList<Branches.BranchReferenceViewModel>? references = null, ComposerMessageSent? onSent = null,
        IReadOnlyList<ExtensionReferenceViewModel>? extensionReferences = null,
        string? composerDraftBody = null, IReadOnlyList<ComposerQuoteViewModel>? composerQuotes = null)
    {
        if (!canSend() || (string.IsNullOrWhiteSpace(text) && outgoing.Count == 0)) return;
        var reply = new MessageItemViewModel(null, text, DateTimeOffset.Now, SendState.Pending)
        {
            IsNew = true,
            SupportsReply = false,
            ParentMessageId = RootId,
            ReplyToMessageId = ReplyTarget?.MessageId ?? RootId,
            MentionIds = resolveMentions(text),
            Attachments = shown,
            Outgoing = outgoing,
            ContextBranchReferences = references ?? [],
            ExtensionReferences = extensionReferences ?? [],
            ComposerDraftBody = composerDraftBody,
            ComposerQuotes = composerQuotes ?? []
        };
        reply.RetryCommand = new RelayCommand(parameter =>
        {
            if (canSend()) StartDelivery(reply, parameter as ComposerMessageSent);
        }, _ => canSend() && reply.IsFailed);
        Draft = string.Empty;
        ReplyTarget = null;
        Append(reply);
        StartDelivery(reply, onSent);
    }

    private void StartDelivery(MessageItemViewModel reply, ComposerMessageSent? onSent)
    {
        var wasFolded = Root.IsThreadFolded;
        if (!wasFolded) onSent?.Invoke(this, reply, null);
        var delivery = DeliverAsync(reply, openOnConfirmation: wasFolded && onSent is null);
        if (wasFolded) onSent?.Invoke(this, reply, delivery);
    }

    /// <summary>Fills a reply's quote from the direct target message it answers; legacy null-target replies stay unquoted.</summary>
    private void Quote(MessageItemViewModel reply)
    {
        reply.ChatRoot = Root;
        if (reply.ReplyToMessageId is not { } targetId) return;
        var target = FindReply(targetId);
        if (target is null && Root.MessageId == targetId) target = Root;
        if (target is not null) SetReplyQuote(reply, target);
        else reply.ReplyToText ??= Loc.T("Chat.0505");
    }

    internal static void SetReplyQuote(MessageItemViewModel reply, MessageItemViewModel target)
    {
        reply.ReplyToText = QuoteOf(target);
        reply.CanJumpToReplyQuote = true;
    }

    private static string QuoteOf(MessageItemViewModel target) =>
        Loc.F("Shell.0045", target.AuthorName, target.PreviewLine);
}
