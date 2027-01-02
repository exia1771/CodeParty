using System.Collections.ObjectModel;
using System.ComponentModel;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    // The shared editor keeps unsent first messages out of the source timeline and draft store.
    private FirstMessageDraft? firstMessage;
    private FirstMessageDraft? newConversation;
    internal event Action? ModelPickerScopeChanging;

    private IEnumerable<MemberViewModel> NewBranchModelMembers => ComposerMembers.Where(member =>
        member.MembershipId is { } id && id != Guid.Empty && (!IsDirect || member.AgentId == DirectAgentId));

    private void DiscardNewConversation()
    {
        if (newConversation is not { } draft) return;
        newConversation = null;
        foreach (var picker in draft.Pickers.Values) picker.Dispose();
    }

    public bool IsStartingConversation => firstMessage is not null;
    public bool IsAsking => firstMessage?.Start is not null;
    public bool IsNewConversation => firstMessage is { Start: null };
    public IReadOnlyList<MemberViewModel> NewConversationMembers => Members.Where(member => !member.IsClone).ToArray();
    public IReadOnlyList<MemberViewModel> ComposerMembers => IsNewConversation ? NewConversationMembers : MentionMembers;
    public bool CanEditComposer => CanSend && firstMessage is not { Locked: true }
        && (!IsNewConversation || newConversation?.Owner.SupportsNewBranchStart == true);
    public bool CanCancelFirstMessage => firstMessage is not { Sending: true } || firstMessage.Request?.CanCancelAttachmentUpload == true;
    public string? QuestionName => firstMessage?.Recipient?.Name;
    public string? QuestionPreview => firstMessage?.Preview;
    public ComposerAttachmentsViewModel ActiveComposer => firstMessage?.Attachments ?? Composer;
    public GroupViewModel? ComposerBranchSource => IsAsking ? null : this;
    public string ComposerText
    {
        get => firstMessage?.Text ?? Draft;
        set
        {
            if (firstMessage is not { } pending) { Draft = value; return; }
            if (!CanEditComposer || pending.Text == value) return;
            pending.Text = value;
            pending.Request = null;
            pending.Attachments.Notice = null;
            sendCommand?.RaiseCanExecuteChanged();
        }
    }

    internal void BeginNewConversation(ConversationBranchesViewModel owner)
    {
        if (Branches != owner || !owner.CanCreate || owner.IsPinned || IsTaskConversation) return;
        if (IsAsking)
        {
            ActiveComposer.Notice = Loc.T("Chat.SideQuestion.Pending");
            return;
        }
        if (newConversation is null)
        {
            newConversation = new FirstMessageDraft(owner, null, null, null, RestoreFirstMessageText);
            ObserveFirstMessage(newConversation);
        }
        SetFirstMessage(newConversation);
        if (!owner.SupportsNewBranchStart)
            newConversation.Attachments.Notice = Loc.T("Branch.Draft.UpdateHub");
    }

    // Leaving the blank page keeps a typed draft available via +, without a persistent list item.
    internal void LeaveNewConversation()
    {
        if (IsNewConversation) SetFirstMessage(null);
    }

    internal void StartSideQuestion(MemberViewModel member, Guid source, Guid? anchor)
    {
        if (Branches is not { CanStartSideQuestion: true } owner || owner.ViewedBranchId != source
            || FindCurrentMember(member) is not { AgentId: { } target } current || !CanSend) return;
        if (firstMessage is not null)
        {
            if (firstMessage.Start is null || firstMessage.Sending || firstMessage.Locked) return;
            if (firstMessage.Start.RecipientAgentId == target && (anchor is null || firstMessage.Start.SourceMessageId == anchor))
            {
                ComposerFocusRequested?.Invoke();
                return;
            }
            if (firstMessage.Attachments.HasItems || firstMessage.Text.Length != 0)
            {
                firstMessage.Attachments.Notice = Loc.T("Chat.SideQuestion.Pending");
                ComposerFocusRequested?.Invoke();
                return;
            }
        }

        var id = anchor ?? LatestPublicMessageId();
        var start = new StartSideQuestionInput { SourceBranchId = source, SourceMessageId = id, RecipientAgentId = target };
        var pending = new FirstMessageDraft(owner, current, start, id is { } key ? FindTimelineMessage(key)?.PreviewLine : null, RestoreFirstMessageText);
        ObserveFirstMessage(pending);
        SetFirstMessage(pending);
    }

    private void ObserveFirstMessage(FirstMessageDraft pending)
    {
        pending.Attachments.ApplyLimit(pending.Owner.AttachmentLimit);
        pending.Attachments.Items.CollectionChanged += (_, _) => pending.Request = null;
        pending.Branches.CollectionChanged += (_, _) =>
        {
            pending.Request = null;
            if (firstMessage != pending) return;
            OnPropertyChanged(nameof(HasBranchReferences));
            RefreshBranchReferenceWarning();
        };
        pending.Extensions.CollectionChanged += (_, _) =>
        {
            pending.Request = null;
            if (firstMessage == pending) OnPropertyChanged(nameof(HasExtensionReferences));
        };
        pending.Attachments.PropertyChanged += (_, args) =>
        {
            if (pending != firstMessage) return;
            if (args.PropertyName is nameof(Composer.IsSendable) or nameof(Composer.HasReady)) sendCommand?.RaiseCanExecuteChanged();
            if (args.PropertyName == nameof(Composer.SendBlockReason)) OnPropertyChanged(nameof(SendToolTip));
        };
    }

    private void RestoreFirstMessageText(string text)
    {
        if (firstMessage is null || !CanEditComposer) return;
        ComposerText = string.IsNullOrEmpty(ComposerText) ? text : ComposerText + Environment.NewLine + text;
        OnPropertyChanged(nameof(ComposerText));
        ComposerFocusRequested?.Invoke();
    }

    private void SetFirstMessage(FirstMessageDraft? next)
    {
        if (firstMessage == next) return;
        if (IsAsking && firstMessage?.Request is { CanCancelAttachmentUpload: true } upload)
            upload.CancelAttachmentUploadCommand.Execute(null);
        var wasNew = IsNewConversation;
        if (wasNew || next is { Start: null }) ModelPickerScopeChanging?.Invoke();
        firstMessage = next;
        if (wasNew != IsNewConversation)
        {
            OnPropertyChanged(nameof(BranchReferences));
            OnPropertyChanged(nameof(HasBranchReferences));
            OnPropertyChanged(nameof(ExtensionReferences));
            OnPropertyChanged(nameof(HasModelPicker));
            OnPropertyChanged(nameof(HasExtensionReferences));
            ReconcileBranchReferences();
            UpdateExtensionSelectionNotice();
        }
        foreach (var name in new[] { nameof(IsStartingConversation), nameof(IsNewConversation),
            nameof(HeaderTitle), nameof(CanSend), nameof(ComposerMembers), nameof(IsAsking), nameof(QuestionName), nameof(QuestionPreview),
            nameof(ActiveComposer), nameof(ComposerText), nameof(ComposerBranchSource), nameof(SendToolTip), nameof(ComposerHint) })
            OnPropertyChanged(name);
        RefreshFirstMessageControls();
        ComposerFocusRequested?.Invoke();
    }

    private void RefreshFirstMessageControls()
    {
        OnPropertyChanged(nameof(CanEditComposer));
        OnPropertyChanged(nameof(CanCancelFirstMessage));
        sendCommand?.RaiseCanExecuteChanged();
    }

    private void CancelFirstMessage()
    {
        if (firstMessage is not { Sending: true } pending)
        {
            var discard = IsNewConversation;
            SetFirstMessage(null);
            if (discard) DiscardNewConversation();
        }
        else if (pending.Request is { CanCancelAttachmentUpload: true } upload)
            upload.CancelAttachmentUploadCommand.Execute(null);
    }

    private async Task SendFirstMessageAsync(FirstMessageDraft pending)
    {
        if (!pending.CanSend || !CanSend) return;
        if (pending.Start is null) ModelPickerScopeChanging?.Invoke();
        var tray = pending.Attachments;
        var body = pending.Text.Trim();
        if (KeyVaultShortcutText.ContainsCommand(body)) { tray.Notice = Loc.T("Chat.0808"); return; }
        if (pending.Start is null && pending.Request is null && EvaluateExtensionSelectionWarning() is { } warning)
        {
            tray.Notice = warning;
            return;
        }
        var mentions = TextMentions(body, ComposerMembers);
        if (pending.Start is { } start && mentions.Any(id => id != start.RecipientAgentId))
        {
            tray.Notice = Loc.T("Chat.SideQuestion.OnlyRecipient");
            return;
        }
        if (!pending.Locked && pending.Pickers.Count > 0 && pending.DiscardInvalidModels(NewBranchModelMembers))
        {
            tray.Notice = Loc.T("Chat.NewBranchModelChanged");
            return;
        }
        // A lost acknowledgement must replay the exact command, including its attachment snapshot.
        var message = pending.Request ??= new MessageItemViewModel(null, body, DateTimeOffset.Now, SendState.Pending)
        {
            NewBranchModels = pending.ModelChoices(),
            MentionIds = pending.Start is null ? mentions : [],
            ContextBranchReferences = pending.Branches.ToArray(),
            ExtensionReferences = pending.Extensions.ToArray(),
            Outgoing = tray.Items.Select(item => item.ToOutgoing()).ToArray()
        };
        pending.Sending = pending.Locked = true;
        tray.Notice = null;
        void OnUploadChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (firstMessage != pending) return;
            if (args.PropertyName == nameof(message.StatusText)) tray.Notice = message.StatusText;
            OnPropertyChanged(nameof(CanCancelFirstMessage));
        }

        message.PropertyChanged += OnUploadChanged;
        RefreshFirstMessageControls();
        try
        {
            var branchId = pending.Start is { } side
                ? await pending.Owner.SendSideQuestionAsync(message, side, pending.Generation)
                : await pending.Owner.SendNewBranchAsync(message, pending.Generation);
            if (branchId is not { } id)
            {
                tray.Notice = Loc.T(pending.Start is null ? "Branch.Draft.Unconfirmed" : "Chat.SideQuestion.Unconfirmed");
                return;
            }
            if (newConversation == pending) DiscardNewConversation();
            if (firstMessage != pending) return;
            if (pending.Start is not null)
            {
                SetFirstMessage(null);
                pending.Owner.OpenSentSideQuestion(id);
            }
            else
            {
                if (pending.Owner.OrdinaryBranches.FirstOrDefault(row => row.BranchId == id) is { } created)
                    pending.Owner.ViewFromRail(created);
                if (firstMessage == pending) SetFirstMessage(null);
            }
        }
        catch (ComposerAttachmentException error)
        {
            if (!message.AttachmentCommitUnconfirmed)
            {
                pending.Request = null;
                pending.Locked = false;
            }
            tray.Notice = error.Message;
        }
        catch (HarnessHubBusinessException error) when (error is not DesktopTransportException)
        {
            if (error.Code is BusinessErrorCodes.AttachmentUploadExpired or BusinessErrorCodes.AttachmentUploadIncomplete
                or BusinessErrorCodes.AttachmentContentMismatch) pending.Request = null;
            pending.Locked = false;
            tray.Notice = error.Code == BusinessErrorCodes.UnsupportedCapability
                && error.Details?.GetValueOrDefault("reason")?.ToString() == "branch_scoped_member"
                ? Loc.T("Chat.SideQuestion.BranchOnly") : UiError.From(error).Message;
        }
        catch (Exception error)
        {
            if (message.UseAttachmentStaging == true && !message.AttachmentCommitStarted) pending.Locked = false;
            tray.Notice = pending.Locked ? Loc.T("Conn.0014") + UiError.From(error).Message + Loc.T("Conn.0015")
                : UiError.From(error).Message;
        }
        finally
        {
            message.PropertyChanged -= OnUploadChanged;
            pending.Sending = false;
            if (firstMessage == pending) RefreshFirstMessageControls();
        }
    }

    private sealed class FirstMessageDraft(ConversationBranchesViewModel owner, MemberViewModel? recipient,
        StartSideQuestionInput? start, string? preview, Action<string> restore)
    {
        internal ConversationBranchesViewModel Owner { get; } = owner;
        internal long Generation { get; } = owner.ConnectionGeneration;
        internal MemberViewModel? Recipient { get; } = recipient;
        internal StartSideQuestionInput? Start { get; } = start;
        internal string? Preview { get; } = preview;
        internal ObservableCollection<BranchReferenceViewModel> Branches { get; } = [];
        internal ObservableCollection<ExtensionReferenceViewModel> Extensions { get; } = [];
        internal Dictionary<Guid, RouteModelPickerViewModel> Pickers { get; } = [];

        internal RouteModelPickerViewModel PickerFor(MemberViewModel member)
        {
            var id = member.MembershipId!.Value;
            if (!Pickers.TryGetValue(id, out var picker))
                Pickers[id] = picker = Owner.CreateDraftPicker(member, () => Request = null);
            return picker;
        }

        internal IReadOnlyList<RequestRouteModelOverrideCommand>? ModelChoices() =>
            Pickers.Values.Select(picker => picker.NewBranchModel).OfType<RequestRouteModelOverrideCommand>()
                .OrderBy(model => model.MembershipId).ToArray() is { Length: > 0 } models ? models : null;

        internal bool DiscardInvalidModels(IEnumerable<MemberViewModel> members)
        {
            var active = members.Select(member => member.MembershipId).ToHashSet();
            var invalid = Pickers.Where(pair => pair.Value.NewBranchModel is not null
                && (!active.Contains(pair.Key) || pair.Value.Settings?.Override is null)).ToArray();
            if (invalid.Length == 0) return false;
            foreach (var (id, picker) in invalid)
            {
                Pickers.Remove(id);
                picker.Dispose();
            }
            Request = null;
            return true;
        }

        internal string Text { get; set; } = "";
        internal ComposerAttachmentsViewModel Attachments { get; } = new(restore);
        internal MessageItemViewModel? Request { get; set; }
        internal bool Locked { get; set; }
        internal bool Sending { get; set; }
        internal bool CanSend => (Start is not null || Owner.SupportsNewBranchStart) && !Sending && Attachments.IsSendable && (Attachments.HasReady || !string.IsNullOrWhiteSpace(Text));
    }
}
