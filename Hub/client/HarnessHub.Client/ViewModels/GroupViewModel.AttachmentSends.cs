using System.Windows.Input;
using HarnessHub.Client.ViewModels.Chat;

namespace HarnessHub.Client.ViewModels;

public sealed partial class GroupViewModel
{
    private readonly Dictionary<Guid, MessageItemViewModel> detachedAttachmentSends = [];
    private bool retryingDetachedAttachmentSends;
    private string? detachedAttachmentSendError;

    public bool HasDetachedAttachmentSends => detachedAttachmentSends.Count > 0;
    public ICommand RetryDetachedAttachmentSendsCommand { get; }

    public string DetachedAttachmentSendStatus => retryingDetachedAttachmentSends
        ? "正在确认附件消息…"
        : detachedAttachmentSendError ?? $"有 {detachedAttachmentSends.Count} 条附件消息的发送结果未确认";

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
                BranchNotice = $"有 {restored} 条附件消息未发送，原文和附件已放回输入框。";
                ComposerFocusRequested?.Invoke();
            }
            else if (confirmed > 0)
            {
                BranchNotice = $"已确认 {confirmed} 条附件消息发送到原会话。";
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
