using System.Collections.ObjectModel;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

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
    public string Title => Loc.F("Member.0092", View.AgentName);
    public string Detail => View.RetryEventId is not null ? Loc.T("Member.0093")
        : Loc.F("Member.0094", View.Attempts);
    public string? CannotRetryReason => View.CanRetry || View.RetryEventId is not null ? null : View.CannotRetryReason switch
    {
        "session_changed" => Loc.T("Member.0095"),
        "new_question_required" => Loc.T("Member.0096"),
        "receiver_unavailable" or "receiver_offline" => Loc.T("Member.0097"),
        "session_closed" => Loc.T("Member.0098"),
        "session_not_ready" => Loc.T("Member.0099"),
        "route_changed" => Loc.T("Member.0100"),
        "branch_deleted" => Loc.T("Member.0101"),
        "already_submitted" => Loc.T("Member.0102"),
        "source_unavailable" or "unsupported_event" => Loc.T("Member.0103"),
        _ => Loc.T("Member.0104")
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
        Status = Items.Count > 0 ? Loc.T("Member.0105") : null;
        foreach (var row in Items) row.SetAvailable(false);
    }
}
