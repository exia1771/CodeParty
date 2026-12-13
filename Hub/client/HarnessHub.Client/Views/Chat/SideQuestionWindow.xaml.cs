using System.Windows;
using System.Windows.Input;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Remote;

namespace HarnessHub.Client.Views.Chat;

public partial class SideQuestionWindow : Window
{
    private readonly ConversationBranchesViewModel branches;
    private readonly long generation;
    private readonly StartSideQuestionInput start;
    private readonly LocalCommand send;
    private readonly ComposerAttachmentsViewModel attachments;
    private MessageItemViewModel? request;
    private bool sending;

    private SideQuestionWindow(ConversationBranchesViewModel branches, MemberViewModel member, Guid source, Guid? anchor)
    {
        InitializeComponent();
        this.branches = branches;
        generation = branches.ConnectionGeneration;
        start = new StartSideQuestionInput
        {
            SourceBranchId = source,
            SourceMessageId = anchor ?? branches.Group.LatestPublicMessageId(),
            RecipientAgentId = member.AgentId
        };
        DataContext = member;
        attachments = new ComposerAttachmentsViewModel(text =>
        {
            if (Composer.Text.Length > 0 && !Composer.Text.EndsWith('\n')) Composer.AppendText(Environment.NewLine);
            Composer.AppendText(text);
            Composer.CaretIndex = Composer.Text.Length;
            Composer.Focus();
        });
        attachments.ApplyLimit(branches.AttachmentLimit);
        AttachmentTray.DataContext = attachments;
        ComposerAttachmentInput.SetPasteTarget(Composer, attachments);
        ComposerAttachmentInput.SetDropTarget(DropRoot, attachments);
        send = new LocalCommand(() => _ = SendAsync(), () => !sending && attachments.IsSendable
            && (attachments.HasReady || !string.IsNullOrWhiteSpace(Composer.Text)));
        SendButton.Command = send;
        ChatInput.SetSendCommand(Composer, send);
        ChatInput.SetBlockedSendCommand(Composer, new LocalCommand(attachments.ExplainBlockedSend));
        Composer.TextChanged += (_, _) => OnDraftChanged();
        attachments.Items.CollectionChanged += (_, _) => OnDraftChanged();
        attachments.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(attachments.IsSendable)) send.RaiseCanExecuteChanged();
        };
        attachments.Removed += _ => Composer.Focus();
        Closed += (_, _) => CancelUpload();
        Loaded += (_, _) => Composer.Focus();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && !ChatInput.GetIsComposing(Composer)) { args.Handled = true; Close(); }
        };
    }

    internal static void Open(Window? owner, ConversationBranchesViewModel branches, MemberViewModel member, Guid source, Guid? anchor)
    {
        var window = new SideQuestionWindow(branches, member, source, anchor);
        if (owner is { IsLoaded: true })
        {
            window.Owner = owner;
            window.ShowActivated = owner.ShowActivated;
            var settings = owner.DataContext switch
            {
                MainWindowViewModel main => main.Settings,
                ChatWindowViewModel chat => chat.Settings,
                _ => null
            };
            ChatInput.SetEnterSends(window.Composer, settings?.EnterSends ?? true);
            ComposerAttachmentInput.SetPasteSettings(window.Composer, settings);
        }
        window.Show();
        OwnedWindowFocus.ActivateAndFocus(window, owner, () => window.Composer.Focus());
    }

    private void OnAttachFileClick(object sender, RoutedEventArgs args)
    {
        var paths = ComposerAttachmentInput.PickFiles(this);
        if (paths.Length == 0) return;
        attachments.AddFiles(paths);
        Composer.Focus();
    }

    private void OnDraftChanged()
    {
        request = null;
        ErrorText.Visibility = Visibility.Collapsed;
        SendButton.Content = Loc.T("Chat.0696");
        send.RaiseCanExecuteChanged();
    }

    private void CancelUpload()
    {
        if (request is { CanCancelAttachmentUpload: true }) request.CancelAttachmentUploadCommand.Execute(null);
    }

    private void OnCancel(object sender, RoutedEventArgs args)
    {
        if (sending) CancelUpload();
        else Close();
    }

    private void SetReadOnly(bool value)
    {
        Composer.IsReadOnly = value;
        AttachmentTray.IsEnabled = AttachFileButton.IsEnabled = !value;
        ComposerAttachmentInput.SetCanAttach(DropRoot, !value);
    }

    private void OnUploadChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (sender is not MessageItemViewModel message) return;
        UploadStatus.Text = message.StatusText;
        CancelButton.IsEnabled = message.CanCancelAttachmentUpload;
        CancelButton.Content = Loc.T(message.CanCancelAttachmentUpload ? "Chat.0594" : "Common.Cancel");
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }

    private async Task SendAsync()
    {
        if (!send.CanExecute(null) || ChatInput.GetIsComposing(Composer)) return;
        var body = Composer.Text.Trim();
        if (KeyVaultShortcutText.ContainsCommand(body)) { ShowError(Loc.T("Chat.0808")); return; }
        if (branches.Group.TextMentions(body).Any(id => id != start.RecipientAgentId))
        {
            ShowError(Loc.T("Chat.SideQuestion.OnlyRecipient"));
            return;
        }
        // A lost acknowledgement must replay the exact command, even after the source window switches branches.
        var message = request ??= new MessageItemViewModel(null, body, DateTimeOffset.Now, SendState.Pending)
        {
            Outgoing = attachments.Items.Select(item => item.ToOutgoing()).ToArray()
        };

        sending = true;
        SetReadOnly(true);
        message.PropertyChanged += OnUploadChanged;
        if (message.Outgoing.Count > 0) UploadStatus.Visibility = Visibility.Visible;
        ErrorText.Visibility = Visibility.Collapsed;
        CancelButton.IsEnabled = false;
        SendButton.Content = Loc.T("Chat.0326");
        send.RaiseCanExecuteChanged();
        try
        {
            var branchId = await branches.SendSideQuestionAsync(message, start, generation);
            if (!IsLoaded) return;
            if (branchId is not { } id)
            {
                ShowError(Loc.T("Chat.SideQuestion.Unconfirmed"));
                return;
            }
            Close();
            branches.OpenSentSideQuestion(id);
        }
        catch (ComposerAttachmentException exception)
        {
            if (!IsLoaded) return;
            if (!message.AttachmentCommitUnconfirmed)
            {
                request = null;
                SetReadOnly(false);
            }
            ShowError(exception.Message);
        }
        catch (HarnessHubBusinessException exception) when (exception is not DesktopTransportException)
        {
            if (!IsLoaded) return;
            if (exception.Code is BusinessErrorCodes.AttachmentUploadExpired or BusinessErrorCodes.AttachmentUploadIncomplete
                or BusinessErrorCodes.AttachmentContentMismatch) request = null;
            SetReadOnly(false);
            ShowError(exception.Code == BusinessErrorCodes.UnsupportedCapability
                && exception.Details?.GetValueOrDefault("reason")?.ToString() == "branch_scoped_member"
                ? Loc.T("Chat.SideQuestion.BranchOnly") : UiError.From(exception).Message);
        }
        catch (Exception exception)
        {
            if (!IsLoaded) return;
            if (message.UseAttachmentStaging == true && !message.AttachmentCommitStarted)
            {
                SetReadOnly(false);
                ShowError(UiError.From(exception).Message);
            }
            else ShowError(Loc.T("Conn.0014") + UiError.From(exception).Message + Loc.T("Conn.0015"));
        }
        finally
        {
            message.PropertyChanged -= OnUploadChanged;
            UploadStatus.Visibility = Visibility.Collapsed;
            sending = false;
            CancelButton.Content = Loc.T("Common.Cancel");
            CancelButton.IsEnabled = true;
            SendButton.Content = Loc.T("Chat.0595");
            send.RaiseCanExecuteChanged();
        }
    }
}
