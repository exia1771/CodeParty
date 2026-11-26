using System.Windows.Threading;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts.Receivers;

internal static class ReceiverEventRetryChecks
{
    public static void Run()
    {
        var calls = 0;
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new ReceiverEventFailureView
        {
            FailureId = Guid.NewGuid(), MembershipId = Guid.NewGuid(), AgentId = Guid.NewGuid(), AgentName = "固定合成好友",
            EventId = Guid.NewGuid(), BranchId = Guid.NewGuid(), Generation = 1, ErrorCode = "participation_stale",
            Attempts = 20, FailedAt = DateTimeOffset.UtcNow, CanRetry = true, ExpectedConnectorId = Guid.NewGuid(),
            ExpectedReceiverInstanceId = Guid.NewGuid(), ExpectedGeneration = 2
        };
        var row = new ReceiverEventFailureRow(view, async current =>
        {
            calls++;
            await finished.Task;
            current.Apply(view with { CanRetry = false, RetryEventId = Guid.NewGuid() });
        });
        Assert(row.RetryCommand.CanExecute(null), "current ready event must offer continue");
        row.RetryCommand.Execute(null);
        row.RetryCommand.Execute(null);
        Assert(calls == 1 && !row.CanRetry && row.View.RetryEventId is null, "pending retry must not double-submit or claim success");
        finished.SetResult();
        var limit = DateTime.UtcNow.AddSeconds(3);
        while (row.View.RetryEventId is null && DateTime.UtcNow < limit)
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert(row.View.RetryEventId is not null && !row.CanRetry && row.Detail == "已重新投递", "service retry receipt must remain distinct from native completion");
        var failures = new ReceiverEventFailuresViewModel();
        failures.Apply([view], _ => Task.CompletedTask);
        Assert(failures.HasItems, "unresolved failures must stay visible");
        failures.Apply([view with { RetryEventId = Guid.NewGuid() }], _ => Task.CompletedTask);
        Assert(!failures.HasItems, "a confirmed retry must retire the old failure banner on the next refresh");

        row.Apply(view with { CanRetry = false, CannotRetryReason = "new_question_required" });
        Assert(!row.RetryCommand.CanExecute(null) && row.CannotRetryReason!.Contains("重新提出"), "stale native approval must direct user to a fresh request");
        row.Apply(view with { CanRetry = true, ExpectedReceiverInstanceId = null });
        Assert(!row.CanRetry, "missing live instance must never enable retry");
        var failed = new ReceiverEventFailureRow(view, _ => Task.FromException(new InvalidOperationException("固定合成失败")));
        failed.RetryCommand.Execute(null);
        Assert(failed.Error is not null && failed.View.RetryEventId is null && failed.CanRetry, "a failed command must preserve retriable state and display its error");
        Console.WriteLine("PASS: receiver event continue prevents duplicates, waits for service confirmation and refuses stale native approvals");
    }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
