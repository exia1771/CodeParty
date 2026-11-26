using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

public sealed class ReceiverEventFailureRow : ObservableObject
{
    private readonly Func<ReceiverEventFailureRow, Task> retry;
    private bool busy;
    private bool available = true;
    private string? error;
    internal string RetryKey { get; private set; } = $"receiver-event-retry-{Guid.NewGuid():N}";
    public ReceiverEventFailureView View { get; private set; }
    public ReceiverEventFailureRow(ReceiverEventFailureView view, Func<ReceiverEventFailureRow, Task> retry)
    {
        View = view;
        this.retry = retry;
        RetryCommand = new RelayCommand(() => _ = RetryAsync(), () => CanRetry);
    }
    public string Title => $"{View.AgentName} · 事件处理失败";
    public string Detail => View.RetryEventId is not null ? "已重新投递"
        : $"会话上下文已过期，已停止自动重试（{View.Attempts} 次）。";
    public string? CannotRetryReason => View.CanRetry || View.RetryEventId is not null ? null : View.CannotRetryReason switch
    {
        "session_changed" => "原请求的会话已变更，请让好友重新提出请求。",
        "new_question_required" => "原审批需要重新确认，请让好友重新提出请求。",
        "receiver_unavailable" or "receiver_offline" => "接入端当前不可用，连接恢复后可再次核对。",
        "session_closed" => "原会话已关闭，请先打开对应会话。",
        "session_not_ready" => "原会话尚未就绪，恢复连接后可继续。",
        "route_changed" => "好友的接入端已变更，请核对连接。",
        "branch_deleted" => "原会话已删除，无法继续这个事件。",
        "already_submitted" => "原事件已提交过结果，请先核对聊天记录。",
        "source_unavailable" or "unsupported_event" => "原事件无法重新投递，请让好友重新提出请求。",
        _ => "当前无法继续，请核对好友连接和原会话。"
    };
    public bool CanRetry => View.CanRetry && View.ExpectedReceiverInstanceId is not null && available && !busy;
    public string? Error => error;
    public ICommand RetryCommand { get; }
    public string AccessibleText => $"{Title}。{Detail} {CannotRetryReason} {Error}";
    public void Apply(ReceiverEventFailureView value)
    {
        if (value.FailureId != View.FailureId) return;
        if (value.ExpectedConnectorId != View.ExpectedConnectorId || value.ExpectedReceiverInstanceId != View.ExpectedReceiverInstanceId
            || value.ExpectedGeneration != View.ExpectedGeneration) RetryKey = $"receiver-event-retry-{Guid.NewGuid():N}";
        View = value;
        available = true;
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
    }
    internal void SetAvailable(bool value)
    {
        available = value;
        OnPropertyChanged(nameof(CanRetry));
        CommandManager.InvalidateRequerySuggested();
    }
    private async Task RetryAsync()
    {
        if (!CanRetry) return;
        busy = true;
        error = null;
        OnPropertyChanged(string.Empty);
        CommandManager.InvalidateRequerySuggested();
        try { await retry(this); }
        catch (Exception exception) { error = UiError.From(exception).Message; }
        finally
        {
            busy = false;
            OnPropertyChanged(string.Empty);
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

public sealed class ReceiverEventFailuresViewModel : ObservableObject
{
    private string? status;
    public string? Status { get => status; private set => SetProperty(ref status, value); }
    public ObservableCollection<ReceiverEventFailureRow> Items { get; } = [];
    public bool HasItems => Items.Count > 0;
    internal void Clear()
    {
        Items.Clear();
        Status = null;
        OnPropertyChanged(nameof(HasItems));
    }
    internal void Apply(IReadOnlyList<ReceiverEventFailureView> values, Func<ReceiverEventFailureRow, Task> retry)
    {
        // The service retains retry receipts for cross-window convergence. The old failure is no
        // longer actionable; a new failed delivery will have its own independent failure record.
        values = values.Where(value => value.RetryEventId is null).ToArray();
        var ids = values.Select(value => value.FailureId).ToHashSet();
        Status = null;
        foreach (var old in Items.Where(row => !ids.Contains(row.View.FailureId)).ToArray()) Items.Remove(old);
        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            var row = Items.FirstOrDefault(row => row.View.FailureId == value.FailureId);
            if (row is null) { row = new(value, retry); Items.Insert(index, row); }
            else
            {
                row.Apply(value);
                var at = Items.IndexOf(row);
                if (at != index) Items.Move(at, index);
            }
        }
        OnPropertyChanged(nameof(HasItems));
    }
    internal void NoteUnavailable()
    {
        Status = Items.Count > 0 ? "暂时无法核对接入端，连接恢复后将刷新继续操作。" : null;
        foreach (var row in Items) row.SetAvailable(false);
    }
}
