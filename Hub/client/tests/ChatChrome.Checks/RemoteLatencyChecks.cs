using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Data.Connection;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;

internal static class RemoteLatencyChecks
{
    public static void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var task = CheckAsync();
        var frame = new DispatcherFrame();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        Console.WriteLine("PASS: transport errors stay specific; slow model reads coalesce, converge and cancel; exact send identities survive lost acknowledgements");
    }

    private static async Task CheckAsync()
    {
        CheckErrors();
        await CheckSlowPickerAsync();
        foreach (var reply in new[] { false, true })
        {
            await CheckConfirmedSendAsync(reply, confirmFirst: true);
            await CheckConfirmedSendAsync(reply, confirmFirst: false);
        }
        CheckAmbiguousTextIsNotAnAcknowledgement();
    }

    private static void CheckErrors()
    {
        foreach (var failure in new[]
        {
            new DesktopTransportException(DesktopTransportError.Timeout, false, true),
            new DesktopTransportException(DesktopTransportError.ProxyAuthenticationRequired, true, false, HttpStatusCode.ProxyAuthenticationRequired),
            new DesktopTransportException(DesktopTransportError.TlsFailure, false, false),
            new DesktopTransportException(DesktopTransportError.ProxyUnavailable, true, true)
        })
        {
            var error = UiError.From(new AggregateException(failure));
            Assert(error.Message == ServerConnection.DescribeTransport(failure) && error.Retryable == failure.Retryable,
                "UI flattened the transport failure or changed retryability");
            Assert(!error.Message.Contains("后台重试", StringComparison.Ordinal), "failure falsely promised automatic operation replay");
        }
        var generic = UiError.From(new HarnessHubBusinessException(BusinessErrorCodes.ServiceUnreachable, "SYNTHETIC", retryable: true));
        Assert(!generic.Message.Contains("后台重试", StringComparison.Ordinal) && generic.Retryable, "generic offline wording promised operation replay");
    }

    private static async Task CheckSlowPickerAsync()
    {
        var project = Guid.NewGuid();
        var member = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var reads = new ConcurrentQueue<HeldRead>();
        var active = 0;
        var maximum = 0;
        async Task<RouteModelSettingsView> ReadAsync(Guid membership, CancellationToken token)
        {
            var held = new HeldRead(membership);
            var count = Interlocked.Increment(ref active);
            maximum = Math.Max(maximum, count);
            reads.Enqueue(held);
            try { return await held.Completion.Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref active); }
        }
        var gateway = new ServiceGateway(
            SearchChecksProxy.Make<IQueryService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IAdminService>((method, args) => method.Name == nameof(IAdminService.GetRouteModelSettingsAsync)
                ? ReadAsync((Guid)args![1]!, (CancellationToken)args[3]!) : throw new NotSupportedException(method.Name)),
            SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name)));
        using var picker = new RouteModelPickerViewModel(gateway, project);
        picker.SetRoute(member);
        await Until(() => reads.Count == 1);
        var pending = Enumerable.Range(0, 80).Select(_ => picker.RefreshAsync()).ToArray();
        await Task.Delay(25);
        Assert(reads.Count == 1 && maximum == 1, "slow reads overlapped");
        reads.ElementAt(0).Completion.SetResult(State(member, 1));
        await Until(() => reads.Count == 2);
        Assert(picker.Settings?.RouteRevision == 1, "pending polls invalidated every successful response");
        Assert(pending.All(task => !task.IsCompleted), "await returned before the requested follow-up read");
        var later = Enumerable.Range(0, 80).Select(_ => picker.RefreshAsync()).ToArray();
        reads.ElementAt(1).Completion.SetResult(State(member, 2));
        await Task.WhenAll(pending);
        await Until(() => reads.Count == 3);
        Assert(picker.Settings?.RouteRevision == 2 && later.All(task => !task.IsCompleted),
            "earlier waiters were held hostage by later polling, or the pending batch completed early");
        reads.ElementAt(2).Completion.SetResult(State(member, 3));
        await Task.WhenAll(later);
        Assert(maximum == 1 && reads.Count == 3 && picker.Settings?.RouteRevision == 3, "bounded reads did not converge");

        var activeRead = picker.RefreshAsync();
        await Until(() => reads.Count == 4);
        var pausedRead = picker.RefreshAsync();
        picker.SetPaused(true);
        await Task.WhenAll(activeRead, pausedRead);
        await Task.Delay(25);
        Assert(reads.Count == 4 && !picker.IsLoading && picker.Error is null, "pausing ran queued reads or reported cancellation as a failure");
        reads.ElementAt(3).Completion.SetResult(State(member, 99));
        Assert(picker.Settings?.RouteRevision == 3, "cancelled read replaced current settings");

        picker.SetPaused(false);
        await Until(() => reads.Count == 5);
        var retired = picker.RefreshAsync();
        picker.SetRoute(replacement);
        await retired;
        await Until(() => reads.Count == 6);
        Assert(reads.ElementAt(5).Member == replacement && picker.Settings is null, "route replacement reused old settings");
        reads.ElementAt(4).Completion.SetResult(State(member, 100));
        reads.ElementAt(5).Completion.SetResult(State(replacement, 4));
        await Until(() => picker.Settings?.MembershipId == replacement);

        var closing = picker.RefreshAsync();
        await Until(() => reads.Count == 7);
        var queued = picker.RefreshAsync();
        picker.Dispose();
        await Task.WhenAll(closing, queued);
        Assert(reads.Count == 7 && active == 0 && !picker.CanPick, "disposed picker retained work or writable choices");

        RouteModelSettingsView State(Guid membership, long revision) => new()
        {
            ProjectId = project, MembershipId = membership, AgentId = Guid.NewGuid(), ConnectorId = Guid.NewGuid(),
            Supported = true, Online = true, RouteRevision = revision,
            Catalog = new ReceiverModelCatalog { Version = "SYNTHETIC", Models = [new ReceiverModelOption { ModelId = "SYNTHETIC_MODEL", ReasoningEfforts = [] }] },
            Effective = new RouteModelEffectiveSelection { Source = RouteModelSources.NativeDefault }
        };
    }

    private static async Task CheckConfirmedSendAsync(bool reply, bool confirmFirst)
    {
        var channel = new HeldChannel();
        var root = Guid.NewGuid();
        var message = new MessageItemViewModel(null, "", DateTimeOffset.Now, SendState.Pending)
        {
            ParentMessageId = reply ? root : null,
            Outgoing = [new OutgoingAttachment("synthetic.png", "image/png", true, [1, 2, 3])]
        };
        IList<ChatItemViewModel> items = reply
            ? new ThreadViewModel(new MessageItemViewModel(null, "SYNTHETIC_ROOT", DateTimeOffset.Now) { MessageId = root },
                "Synthetic", channel, _ => []).Replies
            : new List<ChatItemViewModel>();
        items.Add(message);
        var restored = 0;
        var delivered = GroupViewModel.DeliverAsync(channel, message, items, onDetachedFailure: _ => restored++);
        var stored = Stored(message);
        if (confirmFirst)
            Assert(ProjectConnection.ConfirmLocalMessage(items.OfType<MessageItemViewModel>(), stored), "matching server receipt did not confirm the pending send");
        channel.Completion.SetResult(new SendOutcome(SendState.Failed, Error: "SYNTHETIC_LOST_ACK"));
        await delivered;
        if (!confirmFirst)
        {
            Assert(message.IsFailed && message.Outgoing.Count == 1, "unconfirmed send lost its retry bytes");
            Assert(ProjectConnection.ConfirmLocalMessage(items.OfType<MessageItemViewModel>(), stored), "later server confirmation did not recover a failed send");
        }
        Assert(message.SendState == SendState.Received && message.MessageId == stored.MessageId && message.SendError is null &&
            message.Outgoing.Count == 0 && restored == 0, "late failure downgraded or restored a confirmed send");
        await GroupViewModel.DeliverAsync(channel, message, items);
        Assert(channel.Calls == 1, "a queued retry resent an already-confirmed message");
    }

    private static void CheckAmbiguousTextIsNotAnAcknowledgement()
    {
        var first = new MessageItemViewModel(null, "", DateTimeOffset.Now, SendState.Pending);
        var second = new MessageItemViewModel(null, "", DateTimeOffset.Now, SendState.Pending);
        var locals = new[] { first, second };
        var received = Stored(second);
        Assert(!ProjectConnection.ConfirmLocalMessage(locals, received with { ClientMessageId = null }), "legacy response guessed an acknowledgement from empty image text");
        Assert(!ProjectConnection.ConfirmLocalMessage(locals, received with { AuthorAgentId = Guid.NewGuid() }), "another author confirmed a local send");
        Assert(ProjectConnection.ConfirmLocalMessage(locals, received) && second.MessageId == received.MessageId && first.MessageId is null && first.IsPending,
            "two simultaneous image-only sends were matched by identical text instead of client identity");
        Assert(ProjectConnection.ConfirmLocalMessage(locals, Stored(first)) && first.SendState == SendState.Received,
            "out-of-order confirmations did not settle the other image-only message");
    }

    private static MessageView Stored(MessageItemViewModel local)
    {
        var id = Guid.NewGuid();
        return new MessageView
        {
            MessageId = id, ClientMessageId = local.ClientMessageId.ToString("N"), ProjectId = Guid.NewGuid(),
            ParentMessageId = local.ParentMessageId, ThreadId = local.ParentMessageId ?? id,
            AuthorPrincipalId = "local_user", AuthorName = "Synthetic", Kind = "message", Body = local.Body,
            Mentions = [], CreatedAt = DateTimeOffset.Now
        };
    }

    private sealed class HeldRead(Guid member)
    {
        public Guid Member { get; } = member;
        public TaskCompletionSource<RouteModelSettingsView> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class HeldChannel : IMessageChannel
    {
        public int Calls { get; private set; }
        public TaskCompletionSource<SendOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) { Calls++; return Completion.Task; }
    }

    private static async Task Until(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(5)) throw new InvalidOperationException("Remote latency check timed out");
            await Task.Delay(10);
        }
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
