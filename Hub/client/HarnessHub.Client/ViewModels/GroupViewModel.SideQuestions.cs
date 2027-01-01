using System.ComponentModel;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    // The editor is shared, but a side question never enters the public draft store or the source timeline.
    private QuestionDraft? question;

    public bool IsAsking => question is not null;
    public bool CanEditComposer => CanSend && question is not { Locked: true };
    public bool CanCancelQuestion => question is not { Sending: true } || question.Request?.CanCancelAttachmentUpload == true;
    public string? QuestionName => question?.Recipient.Name;
    public string? QuestionPreview => question?.Preview;
    public ComposerAttachmentsViewModel ActiveComposer => question?.Attachments ?? Composer;
    public GroupViewModel? ComposerBranchSource => IsAsking ? null : this;
    public string ComposerText
    {
        get => question?.Text ?? Draft;
        set
        {
            if (question is not { } pending) { Draft = value; return; }
            if (pending.Locked || pending.Text == value) return;
            pending.Text = value;
            pending.Request = null;
            pending.Attachments.Notice = null;
            sendCommand?.RaiseCanExecuteChanged();
        }
    }

    internal void StartSideQuestion(MemberViewModel member, Guid source, Guid? anchor)
    {
        if (Branches is not { CanStartSideQuestion: true } owner || owner.ViewedBranchId != source
            || FindCurrentMember(member) is not { AgentId: { } target } current || !CanSend) return;
        if (question is not null)
        {
            if (question.Sending || question.Locked) return;
            if (question.Start.RecipientAgentId == target && (anchor is null || question.Start.SourceMessageId == anchor))
            {
                ComposerFocusRequested?.Invoke();
                return;
            }
            if (question.Attachments.HasItems || question.Text.Length != 0)
            {
                question.Attachments.Notice = Loc.T("Chat.SideQuestion.Pending");
                ComposerFocusRequested?.Invoke();
                return;
            }
        }

        var id = anchor ?? LatestPublicMessageId();
        var start = new StartSideQuestionInput { SourceBranchId = source, SourceMessageId = id, RecipientAgentId = target };
        var pending = new QuestionDraft(owner, current, start, id is { } key ? FindTimelineMessage(key)?.PreviewLine : null, RestoreQuestionText);
        pending.Attachments.ApplyLimit(owner.AttachmentLimit);
        pending.Attachments.Items.CollectionChanged += (_, _) => pending.Request = null;
        pending.Attachments.PropertyChanged += (_, args) =>
        {
            if (pending != question) return;
            if (args.PropertyName is nameof(Composer.IsSendable) or nameof(Composer.HasReady)) sendCommand?.RaiseCanExecuteChanged();
            if (args.PropertyName == nameof(Composer.SendBlockReason)) OnPropertyChanged(nameof(SendToolTip));
        };
        SetQuestion(pending);
    }

    private void RestoreQuestionText(string text)
    {
        if (question is null || !CanEditComposer) return;
        ComposerText = string.IsNullOrEmpty(ComposerText) ? text : ComposerText + Environment.NewLine + text;
        OnPropertyChanged(nameof(ComposerText));
        ComposerFocusRequested?.Invoke();
    }

    private void SetQuestion(QuestionDraft? next)
    {
        if (question == next) return;
        if (question?.Request is { CanCancelAttachmentUpload: true } upload)
            upload.CancelAttachmentUploadCommand.Execute(null);
        question = next;
        foreach (var name in new[] { nameof(IsAsking), nameof(QuestionName), nameof(QuestionPreview),
            nameof(ActiveComposer), nameof(ComposerText), nameof(ComposerBranchSource), nameof(SendToolTip), nameof(ComposerHint) })
            OnPropertyChanged(name);
        RefreshQuestionControls();
        ComposerFocusRequested?.Invoke();
    }

    private void RefreshQuestionControls()
    {
        OnPropertyChanged(nameof(CanEditComposer));
        OnPropertyChanged(nameof(CanCancelQuestion));
        sendCommand?.RaiseCanExecuteChanged();
    }

    private void CancelQuestion()
    {
        if (question is not { Sending: true } pending) SetQuestion(null);
        else if (pending.Request is { CanCancelAttachmentUpload: true } upload)
            upload.CancelAttachmentUploadCommand.Execute(null);
    }

    private async Task SendQuestionAsync(QuestionDraft pending)
    {
        if (!pending.CanSend || !CanSend) return;
        var tray = pending.Attachments;
        var body = pending.Text.Trim();
        if (KeyVaultShortcutText.ContainsCommand(body)) { tray.Notice = Loc.T("Chat.0808"); return; }
        if (TextMentions(body).Any(id => id != pending.Start.RecipientAgentId))
        {
            tray.Notice = Loc.T("Chat.SideQuestion.OnlyRecipient");
            return;
        }
        // A lost acknowledgement must replay the exact command, including its attachment snapshot.
        var message = pending.Request ??= new MessageItemViewModel(null, body, DateTimeOffset.Now, SendState.Pending)
        {
            Outgoing = tray.Items.Select(item => item.ToOutgoing()).ToArray()
        };
        pending.Sending = pending.Locked = true;
        tray.Notice = null;
        void OnUploadChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (question != pending) return;
            if (args.PropertyName == nameof(message.StatusText)) tray.Notice = message.StatusText;
            OnPropertyChanged(nameof(CanCancelQuestion));
        }

        message.PropertyChanged += OnUploadChanged;
        RefreshQuestionControls();
        try
        {
            var branchId = await pending.Owner.SendSideQuestionAsync(message, pending.Start, pending.Generation);
            if (question != pending) return;
            if (branchId is not { } id) { tray.Notice = Loc.T("Chat.SideQuestion.Unconfirmed"); return; }
            SetQuestion(null);
            pending.Owner.OpenSentSideQuestion(id);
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
            if (question == pending) RefreshQuestionControls();
        }
    }

    private sealed class QuestionDraft(ConversationBranchesViewModel owner, MemberViewModel recipient,
        StartSideQuestionInput start, string? preview, Action<string> restore)
    {
        internal ConversationBranchesViewModel Owner { get; } = owner;
        internal long Generation { get; } = owner.ConnectionGeneration;
        internal MemberViewModel Recipient { get; } = recipient;
        internal StartSideQuestionInput Start { get; } = start;
        internal string? Preview { get; } = preview;
        internal string Text { get; set; } = "";
        internal ComposerAttachmentsViewModel Attachments { get; } = new(restore);
        internal MessageItemViewModel? Request { get; set; }
        internal bool Locked { get; set; }
        internal bool Sending { get; set; }
        internal bool CanSend => !Sending && Attachments.IsSendable && (Attachments.HasReady || !string.IsNullOrWhiteSpace(Text));
    }
}
