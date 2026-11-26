using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class InteractionApprovalChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        CheckBackgroundTimeout();
        var frame = new DispatcherFrame();
        var task = CheckAsync(screenshots);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task CheckAsync(string? screenshots)
    {
        await CheckOperationAsync(screenshots);
        var pending = View();
        var originalMember = Member(pending) with { Workspace = new ReceiverWorkspaceView
            { Generation = pending.ReceiverContext!.SessionGeneration, RequestId = pending.ReceiverContext.SessionRequestId,
                HistoryAfterEventSeq = 0, State = "ready" } };
        var sent = new List<RespondInteractionCommand>();
        var resets = new List<(InteractionReceiverContext Context, string Key)>();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt,
            async (sender, command) =>
            {
                sent.Add(command);
                await blocked.Task;
                sender.Apply(pending with
                {
                    Version = pending.Version + 1, State = InteractionStates.Answered,
                    Response = new InteractionResponseView { Decision = command.Decision, ApprovalOptionId = command.ApprovalOptionId,
                        OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow },
                    DeliveryState = InteractionDeliveryStates.Received
                });
            },
            (_, context, key) =>
            {
                resets.Add((context, key));
                return resets.Count == 1
                    ? Task.FromException(new HarnessHubBusinessException(BusinessErrorCodes.ResourceBusy, "Fixed synthetic busy"))
                    : Task.CompletedTask;
            });
        card.Apply(pending);
        card.ApplyWorkspace(originalMember);
        Assert(sent.Count == 0 && card.ShowsApprovalOptions && card.ApprovalOptions.Count == 1, "displaying options submitted or preselected an approval");
        Assert(!card.ConfirmResetCommand.CanExecute(null), "pending card can reset a session");

        var group = new GroupViewModel("固定审批演示", "固定合成检查", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        group.Append(card);
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var template = (DataTemplate)view.FindResource(new DataTemplateKey(typeof(InteractionCardViewModel)));
        var content = new ContentControl { Content = card, ContentTemplate = template, Margin = new Thickness(12),
            VerticalContentAlignment = VerticalAlignment.Top };
        var window = new Window
        {
            Content = content, Width = 740, Height = 940, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic approval scope check"
        };
        window.Show();
        try
        {
            await DrainAsync();
            Descendants<Border>(content).Single(border => border.Name == "InteractionBubble").VerticalAlignment = VerticalAlignment.Top;
            window.UpdateLayout();
            await DrainAsync();
            var once = Descendants<Button>(window).Single(button => AutomationProperties.GetName(button) == "批准这一次操作");
            var reject = Descendants<Button>(window).Single(button => button.IsVisible && ReferenceEquals(button.Command, card.RejectCommand));
            Assert(Math.Abs(reject.ActualHeight - once.ActualHeight) < 0.1
                && Math.Abs(reject.TranslatePoint(new Point(), content).Y - once.TranslatePoint(new Point(), content).Y) < 0.1,
                "single-use and reject buttons do not share the same height and top edge");
            var scoped = Descendants<Button>(window).Single(button => button.DataContext is InteractionApprovalOptionViewModel);
            Assert(once.IsVisible && scoped.IsVisible && once.IsEnabled && scoped.IsEnabled, "actual card lost its separate once/session buttons");
            Assert(!once.IsDefault && !scoped.IsDefault, "approval uses an implicit Enter default");
            Assert(AutomationProperties.GetName(scoped).Contains(pending.ApprovalOptions[0].Description, StringComparison.Ordinal),
                "screen reader name omitted the native scope description");
            Assert(Descendants<TextBox>(window).Any(box => box.IsReadOnly && box.Text == pending.ApprovalOptions[0].Description),
                "native scope description is not selectable");
            // 2026-11-10 一期 R8: the simplified card shows the command inline (no details toggle) next to the description and scope.
            var command = Descendants<TextBlock>(window).Single(block => block.Name == "ApprovalCommand");
            Assert(command.IsVisible && new System.Windows.Documents.TextRange(command.ContentStart, command.ContentEnd).Text == pending.Action!.Summary
                && Descendants<TextBox>(window).Any(box => box.IsVisible && box.Text == pending.Body),
                "the simplified approval card must show the description and the full command together");
            Save(content, screenshots, "approval-scopes-pending.png");
            Invoke(scoped);
            await Until(() => sent.Count == 1);
            Assert(sent[0].ApprovalOptionId == "session-cache" && sent[0].Decision == InteractionDecisions.Approve
                && sent[0].ExpectedVersion == pending.Version, "native scope choice did not preserve original identity/version");
            Assert(card.IsBusy && !once.IsEnabled && !scoped.IsEnabled, "approval can be submitted again while awaiting the service");
            blocked.SetResult();
            await Until(() => !card.IsBusy && card.IsAnswered);
            Assert(card.AnswerSummary!.Contains("本会话内记住此类批准", StringComparison.Ordinal)
                && !card.AnswerSummary!.Contains("批准这一次", StringComparison.Ordinal), "answered card discarded the selected native range");
            Assert(card.StatusText.Contains("还没报告", StringComparison.Ordinal) && !card.StatusText.Contains("已生效", StringComparison.Ordinal),
                "delivery receipt was promoted to a verified grant");

            card.RequestResetCommand.Execute(null);
            Assert(resets.Count == 0 && card.IsResetConfirmationVisible, "opening reset confirmation already reset the context");
            card.CancelResetCommand.Execute(null);
            Assert(resets.Count == 0 && !card.IsResetConfirmationVisible, "cancel reset changed the context");
            card.RequestResetCommand.Execute(null);
            await DrainAsync();
            Assert(Descendants<TextBlock>(window).Any(block => block.IsVisible && block.Text.Contains("原生上下文", StringComparison.Ordinal)
                && block.Text.Contains("聊天历史", StringComparison.Ordinal)), "reset confirmation omitted context loss/history retention");
            Save(content, screenshots, "approval-scopes-reset-confirm.png");
            card.ConfirmResetCommand.Execute(null);
            await Until(() => !card.IsBusy && card.Error is not null);
            Assert(resets.Count == 1 && card.CanResetSession && !card.ApprovalSessionNotice.Contains("已请求", StringComparison.Ordinal),
                "busy refusal was reported as a reset request");
            card.ConfirmResetCommand.Execute(null);
            await Until(() => !card.IsBusy && resets.Count == 2);
            Assert(resets[0].Key == resets[1].Key && resets.All(reset => reset.Context == pending.ReceiverContext),
                "reset retry changed its idempotency key or original session identity");
            Assert(!card.CanResetSession && card.ApprovalSessionNotice.Contains("尚未确认", StringComparison.Ordinal),
                "accepted desired generation prematurely reported revocation complete");

            var member = originalMember;
            var next = new ReceiverWorkspaceView { Generation = pending.ReceiverContext!.SessionGeneration + 1,
                RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 10, State = "pending" };
            card.ApplyWorkspace(member with { Workspace = next });
            Assert(card.ApprovalSessionNotice.Contains("等待", StringComparison.Ordinal), "pending receiver reset was shown as complete");
            card.ApplyWorkspace(member with { Workspace = next with { State = "failed" } });
            Assert(card.ApprovalSessionNotice.Contains("失败", StringComparison.Ordinal)
                && !card.ApprovalSessionNotice.Contains("已确认就绪", StringComparison.Ordinal), "failed native reset claimed revocation");
            card.ApplyWorkspace(member with { Workspace = next with { State = "ready", Applied = new ReceiverWorkspaceReport
                { Generation = next.Generation, RequestId = Guid.NewGuid(), State = "ready" } } });
            Assert(!card.ApprovalSessionNotice.Contains("已确认就绪", StringComparison.Ordinal), "wrong native request receipt confirmed revocation");
            card.ApplyWorkspace(member with { Workspace = next with { State = "ready", Applied = new ReceiverWorkspaceReport
                { Generation = next.Generation, RequestId = next.RequestId, State = "ready" } } });
            Assert(card.ApprovalSessionNotice.Contains("旧会话的授权不再沿用", StringComparison.Ordinal) && !card.CanResetSession,
                "matching ready receipt did not end the old scope");
            Assert(!card.NeedsReceiverRefresh, "completed scope history keeps polling the receiver");
            await DrainAsync();
            Save(content, screenshots, "approval-scopes-reset-ready.png");
            card.ApplyWorkspace(member with { MembershipId = Guid.NewGuid(), Workspace = next with { State = "ready", Applied = new ReceiverWorkspaceReport
                { Generation = next.Generation, RequestId = next.RequestId, State = "ready" } } });
            Assert(!card.ApprovalSessionNotice.Contains("已确认就绪", StringComparison.Ordinal), "new membership receipt confirmed an old membership's revocation");
        }
        finally { window.Close(); }

        var onceSent = new List<RespondInteractionCommand>();
        var onceCard = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, "固定单次", pending.CreatedAt,
            (_, command) => { onceSent.Add(command); return Task.CompletedTask; });
        onceCard.Apply(pending with { ApprovalOptions = [], ReceiverContext = null, ApprovalSessionState = null });
        Assert(!onceCard.ShowsApprovalOptions && onceCard.ApprovalNote.Contains("仅提供单次", StringComparison.Ordinal), "legacy card invented a native session option");
        onceCard.ApproveCommand.Execute(null);
        await Until(() => onceSent.Count == 1 && !onceCard.IsBusy);
        Assert(onceSent[0].ApprovalOptionId is null && onceSent[0].Decision == InteractionDecisions.Approve, "once approval acquired a session range");
        onceCard.RejectCommand.Execute(null);
        await Until(() => onceSent.Count == 2 && !onceCard.IsBusy);
        Assert(onceSent[1].ApprovalOptionId is null && onceSent[1].Decision == InteractionDecisions.Reject, "reject carried a remembered grant");

        var answered = pending with { State = InteractionStates.Answered, Response = new InteractionResponseView
            { Decision = InteractionDecisions.Approve, ApprovalOptionId = "session-cache", OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow } };
        var stale = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, "固定旧卡", pending.CreatedAt,
            (_, _) => Task.CompletedTask, (_, _, _) => throw new InvalidOperationException("A stale card attempted reset"));
        stale.Apply(answered with { ApprovalSessionState = "unavailable" });
        Assert(!stale.CanResetSession && stale.ApprovalSessionNotice.Contains("无法核对", StringComparison.Ordinal), "unavailable lease claimed a verified reset");
        stale.Apply(answered with { ApprovalSessionState = "ended" });
        Assert(!stale.CanResetSession && stale.ApprovalSessionNotice.Contains("不能据此确认", StringComparison.Ordinal), "desired session change was claimed as native completion");
        stale.Apply(answered);
        stale.ApplyWorkspace(Member(pending) with { Workspace = new ReceiverWorkspaceView
            { Generation = pending.ReceiverContext!.SessionGeneration + 1, RequestId = Guid.NewGuid(), HistoryAfterEventSeq = 10, State = "pending" } });
        Assert(!stale.CanResetSession, "a stale card can reset a newer desired session");
        stale.ConfirmResetCommand.Execute(null);
        Console.WriteLine("PASS: native approval choices, single-use compatibility, explicit reset confirmation, stable retry identity, pending/failed/ready receipts and stale-session isolation");
    }

    private static async Task CheckOperationAsync(string? screenshots)
    {
        var legacy = View();
        var operation = new InteractionOperationView { OperationId = Guid.NewGuid(), SourceEventId = Guid.NewGuid(),
            State = "pending", ApprovedSteps = 0, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30) };
        var pending = legacy with { Operation = operation, ApprovalOptions = [new InteractionApprovalOption
            { OptionId = "provided-operation-id", Label = "批准本次操作", Scope = "operation", Fingerprint = "fixed-operation",
                Description = "固定合成范围：本条请求处理期间，当前接收实例内后续不同命令；请求结束即失效。" }, .. legacy.ApprovalOptions] };
        var sent = new List<RespondInteractionCommand>();
        var revoked = new List<(RevokeInteractionApprovalCommand Command, string Key)>();
        var card = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt,
            (sender, command) =>
            {
                sent.Add(command);
                sender.Apply(pending with { Version = 4, State = InteractionStates.Answered,
                    Operation = operation with { State = command.ApprovalOptionId == "provided-operation-id" ? "active" : "not_granted" },
                    Response = new InteractionResponseView { Decision = command.Decision, ApprovalOptionId = command.ApprovalOptionId,
                        OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow }, DeliveryState = InteractionDeliveryStates.Received });
                return Task.CompletedTask;
            }, revokeOperation: (sender, command, key) =>
            {
                revoked.Add((command, key));
                if (revoked.Count == 1) throw new IOException("Fixed synthetic retry");
                sender.Apply(pending with { Version = 15, State = InteractionStates.Answered,
                    Operation = operation with { State = "revoked", ApprovedSteps = 10 },
                    Response = new InteractionResponseView { Decision = InteractionDecisions.Approve, ApprovalOptionId = "provided-operation-id",
                        OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow }, DeliveryState = InteractionDeliveryStates.Applied });
                return Task.CompletedTask;
            });
        card.Apply(pending);
        Assert(sent.Count == 0 && card.HasOperationOption && card.ApprovalOptions.Count == 1, "operation was auto-selected or duplicated in the native options list");
        var group = new GroupViewModel("固定操作演示", "固定合成检查", [Colors.CadetBlue, Colors.SteelBlue], [], new Channel());
        var view = new ChatView { DataContext = new ChatFixture(group) };
        var template = (DataTemplate)view.FindResource(new DataTemplateKey(typeof(InteractionCardViewModel)));
        var content = new ContentControl { Content = card, ContentTemplate = template, Margin = new Thickness(12), VerticalContentAlignment = VerticalAlignment.Top };
        var window = new Window { Content = content, Width = 740, Height = 1100, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic operation approval check" };
        window.Show();
        try
        {
            await DrainAsync();
            Descendants<Border>(content).Single(border => border.Name == "InteractionBubble").VerticalAlignment = VerticalAlignment.Top;
            await DrainAsync();
            var main = Descendants<Button>(window).Single(button => ReferenceEquals(button.Command, card.ApproveOperationCommand));
            var once = Descendants<Button>(window).Single(button => AutomationProperties.GetName(button) == "只批准这一步操作");
            Assert(main.IsVisible && once.IsVisible && !main.IsDefault && !once.IsDefault, "operation and once buttons are not explicit keyboard choices");
            Assert(AutomationProperties.GetName(main).Contains(pending.ApprovalOptions[0].Description, StringComparison.Ordinal), "operation UIA omitted scope");
            Assert(Descendants<TextBox>(window).Any(box => box.IsReadOnly && box.Text == pending.ApprovalOptions[0].Description), "operation range is not copyable");
            Save(content, screenshots, "operation-approval-pending.png");
            var reject = Descendants<Button>(window).Single(button => button.IsVisible && ReferenceEquals(button.Command, card.RejectCommand));
            var buttons = new[] { main, once, reject };
            foreach (var button in buttons)
            {
                var origin = button.TranslatePoint(new Point(), content);
                var name = ReferenceEquals(button.Command, card.RejectCommand) ? "reject"
                    : ReferenceEquals(button.Command, card.ApproveOperationCommand) ? "operation" : "once";
                Console.WriteLine($"Approval button: {name} top={origin.Y:F2}, height={button.ActualHeight:F2}");
                Assert(Math.Abs(button.ActualHeight - once.ActualHeight) < 0.1
                    && Math.Abs(origin.Y - once.TranslatePoint(new Point(), content).Y) < 0.1,
                    "operation, once and reject buttons do not share the same height and top edge");
            }
            Invoke(main);
            await Until(() => !card.IsBusy && card.HasOperationApproval);
            Assert(sent.Count == 1 && sent[0].ApprovalOptionId == "provided-operation-id" && sent[0].ExpectedVersion == pending.Version,
                "main operation action did not send the offered ID/version");
            var response = new InteractionResponseView { Decision = InteractionDecisions.Approve, ApprovalOptionId = "provided-operation-id",
                OptionIds = [], AnsweredBy = "local_user", AnsweredAt = DateTimeOffset.UtcNow };
            for (var steps = 1; steps <= 10; steps++)
                card.Apply(pending with { Version = 4 + steps, State = InteractionStates.Answered, Response = response,
                    Operation = operation with { State = "active", ApprovedSteps = steps }, DeliveryState = InteractionDeliveryStates.Applied });
            await DrainAsync();
            Assert(sent.Count == 1 && card.Version == 14 && card.OperationStepsText.Contains("10", StringComparison.Ordinal)
                && card.OperationStepsText.Contains("不代表执行成功", StringComparison.Ordinal), "ten authorization updates sent another approval or claimed success");
            card.Apply(pending with { Version = 13, Operation = operation with { ApprovedSteps = 2 } });
            Assert(card.Version == 14 && card.OperationStepsText.Contains("10", StringComparison.Ordinal), "late counter response overwrote the newer operation version");
            Assert(!card.CanResetSession && card.CanRevokeOperation && card.NeedsReceiverRefresh && !card.HasApprovalSessionNotice,
                "operation masqueraded as native session authorization");
            Assert(card.StatusText == "已答复 · Harness 报告已交回原请求", "operation count changed the native reply receipt");
            Save(content, screenshots, "operation-approval-ten-steps.png");
            var stop = Descendants<Button>(window).Single(button => ReferenceEquals(button.Command, card.RevokeOperationCommand));
            Invoke(stop);
            await Until(() => !card.IsBusy && card.Error is not null);
            Assert(card.CanRevokeOperation && card.OperationStateText.Contains("自动批准中", StringComparison.Ordinal), "failed revoke optimistically revoked the grant");
            Invoke(stop);
            await Until(() => !card.IsBusy && revoked.Count == 2);
            Assert(revoked[0] == revoked[1] && revoked[0].Command.ExpectedVersion == 14, "revoke retry changed identity/version");
            Assert(!card.CanRevokeOperation && !card.NeedsReceiverRefresh && card.OperationStateText.Contains("已停止", StringComparison.Ordinal), "revoked history still auto-refreshes or offers revoke");
            Save(content, screenshots, "operation-approval-revoked.png");
            foreach (var state in new[] { "completed", "cancelled", "failed", "expired", "not_granted" })
            {
                card.Apply(pending with { Version = 16, State = InteractionStates.Answered, Response = response,
                    Operation = operation with { State = state, ApprovedSteps = 10 } });
                Assert(!card.NeedsReceiverRefresh && !card.CanRevokeOperation, $"terminal {state} still polls or allows revoke");
            }
            card.Apply(pending with { Version = 17, State = InteractionStates.Answered, Response = response,
                Operation = operation with { State = "unavailable" } });
            Assert(card.NeedsReceiverRefresh && !card.CanRevokeOperation, "unavailable grant not checked or can be revoked");
            card.Apply(pending with { InteractionId = Guid.NewGuid(), Version = 100 });
            Assert(card.Version == 17, "another request overwrote an old card");
        }
        finally { window.Close(); }

        foreach (var approve in new[] { true, false })
        {
            RespondInteractionCommand? result = null;
            var choice = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt,
                (_, command) => { result = command; return Task.CompletedTask; });
            choice.Apply(pending);
            (approve ? choice.ApproveCommand : choice.RejectCommand).Execute(null);
            await Until(() => result is not null && !choice.IsBusy);
            Assert(result!.ApprovalOptionId is null && result.Decision == (approve ? InteractionDecisions.Approve : InteractionDecisions.Reject), "single step/reject acquired an operation grant");
            choice.Apply(pending with { Operation = null });
            Assert(!choice.HasOperationOption && !choice.ApproveOperationCommand.CanExecute(null), "operation option was invented without context");
        }
        Console.WriteLine("PASS: actual operation UIA buttons, ten-step single approval, server states, once/reject isolation and stable revoke retry");
    }

    /// <summary>branch-sessions.md §6.4: a card the Hub closed after 10 minutes in a background branch session says so (close_detail).</summary>
    private static void CheckBackgroundTimeout()
    {
        var pending = View();
        var card = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt, (_, _) => Task.CompletedTask);
        card.Apply(pending with { Version = pending.Version + 1, State = InteractionStates.Closed, CloseReason = InteractionCloseReasons.Expired, CloseDetail = "background_timeout" });
        if (!card.StatusText.StartsWith("后台超时自动拒绝", StringComparison.Ordinal))
            throw new InvalidOperationException("background timeout card did not say it was refused automatically: " + card.StatusText);
        var plain = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt, (_, _) => Task.CompletedTask);
        plain.Apply(pending with { Version = pending.Version + 1, State = InteractionStates.Closed, CloseReason = InteractionCloseReasons.Expired });
        if (plain.StatusText != "已过期，没有答复") throw new InvalidOperationException("ordinary expiry text changed: " + plain.StatusText);
    }

    private static InteractionView View() => new()
    {
        InteractionId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), MessageId = Guid.NewGuid(),
        RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
        Kind = InteractionKinds.ToolApproval, Title = "固定合成审批：读取测试目录", Options = [], AllowText = false,
        Body = "读取测试目录，核对构建输出。",
        Action = new InteractionAction { Tool = "command", Summary = "固定命令 Get-ChildItem", Scope = "固定测试目录", Fingerprint = "fixed-action" },
        State = InteractionStates.Pending, Version = 3, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
        ReceiverContext = new InteractionReceiverContext { ReceiverInstanceId = Guid.NewGuid(), SessionGeneration = 7,
            SessionRequestId = Guid.NewGuid(), NativeSessionRef = "fixed-native-thread" }, ApprovalSessionState = "current",
        ApprovalOptions = [new InteractionApprovalOption { OptionId = "session-cache", Label = "本会话内记住此类批准", Scope = "native_session",
            Description = "仅在此原生会话的相同审批缓存范围内记住选择；接收端重启会重置原生上下文，Hub 聊天历史保留。", Fingerprint = "fixed-option" }]
    };

    private static MemberView Member(InteractionView view) => new()
    {
        AgentId = view.RequesterAgentId, MembershipId = Guid.NewGuid(), ParticipationConnectorId = view.RequesterConnectorId,
        Name = "固定合成好友", Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0
    };

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task Until(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!ready()) { if (DateTime.UtcNow > until) throw new TimeoutException("Approval UI check timed out"); await Task.Delay(10); }
        await DrainAsync();
    }

    private static async Task DrainAsync() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Save(FrameworkElement content, string? folder, string name)
    {
        if (folder is null) return;
        content.UpdateLayout();
        var card = Descendants<Border>(content).Single(border => border.Name == "InteractionBubble");
        // Render the template itself at its origin, without the timeline's left indent.
        card.Margin = new Thickness(0);
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth), (int)Math.Ceiling(card.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(card);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name)); encoder.Save(stream);
    }
    private sealed class Channel : IMessageChannel
    { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
}
