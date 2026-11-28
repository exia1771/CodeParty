using System.Windows.Input;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    private readonly Dictionary<Guid, MessageItemViewModel> detachedAttachmentSends = [];
    private bool retryingDetachedAttachmentSends;
    private string? detachedAttachmentSendError;

    public bool HasDetachedAttachmentSends => detachedAttachmentSends.Count > 0;
    public ICommand RetryDetachedAttachmentSendsCommand { get; }

    public string DetachedAttachmentSendStatus => retryingDetachedAttachmentSends
        ? Loc.T("Shell.0018")
        : detachedAttachmentSendError ?? Loc.F("Shell.0019", detachedAttachmentSends.Count);

    private void RetainDetachedAttachmentSend(MessageItemViewModel message)
    {
        // On a branch switch/thread close, keep the same message outside the new timeline. Reconstructing
        // an editable draft here would assign a new key even though the previous commit could be durable.
        Items.Remove(message);
        if (!detachedAttachmentSends.TryAdd(message.ClientMessageId, message)) return;
        detachedAttachmentSendError = null;
        NotifyDetachedAttachmentSends();
    }

    private async Task RetryDetachedAttachmentSendsAsync()
    {
        if (retryingDetachedAttachmentSends || !CanSend) return;
        retryingDetachedAttachmentSends = true;
        detachedAttachmentSendError = null;
        NotifyDetachedAttachmentSends();
        var confirmed = 0;
        var restored = 0;
        try
        {
            foreach (var message in detachedAttachmentSends.Values.ToArray())
            {
                if (!CanSend) break;
                // The group's channel is scoped to this project. The message retains the original branch,
                // reply target, client id, upload id and manifest, even when another thread is now visible.
                await DeliverAsync(channel, message, Items);
                if (message.MessageId is not null)
                {
                    detachedAttachmentSends.Remove(message.ClientMessageId);
                    confirmed++;
                }
                else if (!message.AttachmentCommitUnconfirmed)
                {
                    detachedAttachmentSends.Remove(message.ClientMessageId);
                    RestoreSendToComposer(message);
                    restored++;
                }
                else
                {
                    detachedAttachmentSendError = message.SendError;
                }
            }

            if (restored > 0)
            {
                BranchNotice = Loc.F("Shell.0020", restored);
                ComposerFocusRequested?.Invoke();
            }
            else if (confirmed > 0)
            {
                BranchNotice = Loc.F("Shell.0021", confirmed);
            }
        }
        finally
        {
            retryingDetachedAttachmentSends = false;
            NotifyDetachedAttachmentSends();
        }
    }

    private void NotifyDetachedAttachmentSends()
    {
        OnPropertyChanged(nameof(HasDetachedAttachmentSends));
        OnPropertyChanged(nameof(DetachedAttachmentSendStatus));
        CommandManager.InvalidateRequerySuggested();
    }
}
