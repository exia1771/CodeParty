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
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts.Interactions;

/// <summary>
/// The native session-scope choice (the released "remember this kind of approval in this session" entry) must stay on
/// the pending approval card face instead of hiding behind the details toggle, must submit exactly its declared scope,
/// and must not exist at all when the Harness offered no verified native scope.
/// </summary>
internal static class ApprovalScopeEntryChecks
{
    public static void Run(string? screenshots)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = CheckAsync(screenshots);
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }

    private static async Task CheckAsync(string? screenshots)
    {
        await CheckCapableCardAsync(screenshots);
        CheckCardWithoutNativeScope(screenshots);
        CheckOperationOnlyCard(screenshots);
        Console.WriteLine("PASS: native session scope entry is on the pending card face only when offered, and submits only its declared scope");
    }

    private static async Task CheckCapableCardAsync(string? screenshots)
    {
        var pending = PendingView(withSessionScope: true);
        var sent = new List<RespondInteractionCommand>();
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
            });
        card.Apply(pending);
        var bubble = Bubble(card);
        var view = new FriendActivityBubbleView { DataContext = bubble };
        var window = Show(view, 760, 620);
        try
        {
            await DrainAsync();
            Assert(sent.Count == 0 && !bubble.IsPendingDetailsExpanded && !bubble.ShowsPendingExpandedArea,
                "the native session scope entry is not reachable on the card face without expanding details");
            var scopes = (ItemsControl)view.FindName("PendingApprovalScopes");
            Assert(scopes.IsVisible, "the pending card face did not show the native session scope block");
            var option = Descendants<Button>(window).Single(button => button.DataContext is InteractionApprovalOptionViewModel);
            var once = Descendants<Button>(window).Single(button => ReferenceEquals(button.Command, card.ApproveCommand));
            Assert(option.IsVisible && option.IsEnabled && once.IsVisible,
                "the restored scope entry or the single-use approval disappeared from the pending card");
            var declared = card.ApprovalOptions[0];
            Assert(declared.Scope == "native_session" && declared.OptionId == "native-session",
                "the card face entry is not the declared native session scope");
            var description = Descendants<TextBox>(window).Single(box => box.IsVisible && box.Text == declared.Description);
            Assert(description.IsVisible, "the declared scope text is not shown next to the entry");
            Assert(AutomationProperties.GetName(option).Contains(declared.Label, StringComparison.Ordinal)
                && AutomationProperties.GetName(option).Contains(declared.Description, StringComparison.Ordinal),
                "screen reader name omitted the label or the declared scope");
            Save(window, screenshots, "approval-scope-entry-face.png");

            Invoke(option);
            await Until(() => sent.Count == 1);
            Assert(sent[0].Decision == InteractionDecisions.Approve && sent[0].ApprovalOptionId == declared.OptionId
                && sent[0].ExpectedVersion == pending.Version && sent[0].OptionIds is null,
                "the entry did not submit exactly its declared scope and version");
            Assert(card.IsBusy && !option.IsEnabled && !once.IsEnabled && !declared.ApproveCommand.CanExecute(null),
                "the entry can be submitted again while awaiting the service");
            declared.ApproveCommand.Execute(null);
            await DrainAsync();
            Assert(sent.Count == 1, "a repeated click submitted the scope grant twice");
            blocked.SetResult();
            await Until(() => !card.IsBusy && card.IsAnswered);
            Assert(card.HasSessionApproval && !card.HasOperationApproval
                && card.AnswerSummary!.Contains(declared.Label, StringComparison.Ordinal),
                "the answered card lost the selected native session scope");
            await DrainAsync();
            Assert(!scopes.IsVisible
                && Descendants<Button>(window).Where(button => button.DataContext is InteractionApprovalOptionViewModel).All(button => !button.IsVisible),
                "an answered card still offers the scope entry");
            Save(window, screenshots, "approval-scope-entry-answered.png");
        }
        finally { window.Close(); }
    }

    private static void CheckCardWithoutNativeScope(string? screenshots)
    {
        var pending = PendingView(withSessionScope: false);
        var card = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt,
            (_, _) => Task.CompletedTask);
        card.Apply(pending);
        var view = new FriendActivityBubbleView { DataContext = Bubble(card) };
        var window = Show(view, 760, 420);
        try
        {
            Drain();
            Assert(card.ApprovalOptions.Count == 0 && !card.ShowsApprovalOptions,
                "a once-only card invented a native session scope");
            Assert(!Descendants<Button>(window).Any(button => button.DataContext is InteractionApprovalOptionViewModel),
                "a card without native session capability still shows the scope entry");
            Assert(view.FindName("PendingApprovalScopes") is ItemsControl { IsVisible: false },
                "a card without native session capability still shows the scope block");
            Assert(Descendants<Button>(window).Any(button => ReferenceEquals(button.Command, card.ApproveCommand) && button.IsVisible),
                "the single-use approval disappeared from a once-only card");
            Save(window, screenshots, "approval-scope-entry-absent.png");
        }
        finally { window.Close(); }
    }

    private static void CheckOperationOnlyCard(string? screenshots)
    {
        var pending = PendingView(withSessionScope: false, withOperationScope: true);
        var card = new InteractionCardViewModel(pending.InteractionId, pending.MessageId, null, pending.Title, pending.CreatedAt,
            (_, _) => Task.CompletedTask);
        card.Apply(pending);
        var view = new FriendActivityBubbleView { DataContext = Bubble(card) };
        var window = Show(view, 760, 420);
        try
        {
            Drain();
            Assert(card.HasOperationOption && card.ApprovalOptions.Count == 0 && !card.ShowsApprovalOptions,
                "a per-turn grant was mistaken for a native session scope");
            Assert(!Descendants<Button>(window).Any(button => button.DataContext is InteractionApprovalOptionViewModel)
                && view.FindName("PendingApprovalScopes") is ItemsControl { IsVisible: false },
                "a card that only offers a per-turn grant shows the always-allow-style entry");
            Save(window, screenshots, "approval-scope-entry-operation-only.png");
        }
        finally { window.Close(); }
    }

    private static InteractionView PendingView(bool withSessionScope, bool withOperationScope = false)
    {
        var options = new List<InteractionApprovalOption>();
        if (withOperationScope)
        {
            options.Add(new InteractionApprovalOption
            {
                OptionId = "operation", Label = "批准本次操作", Scope = "operation", Fingerprint = "fixed-operation-option",
                Description = "允许接收端在处理本条请求时批准后续命令；处理结束、取消、撤销或授权到期即失效，不跨消息或会话。每个命令仍由 Hub 检查授权。"
            });
        }
        if (withSessionScope)
        {
            options.Add(new InteractionApprovalOption
            {
                OptionId = "native-session", Label = "本会话内记住批准", Scope = "native_session", Fingerprint = "fixed-session-option",
                Description = "仅此原生会话缓存的同类请求，由 Claude Code 判断匹配范围；不是允许所有操作。新开会话或接收端重启会重置原生上下文，聊天历史保留。"
            });
        }

        return new InteractionView
        {
            InteractionId = Guid.NewGuid(), ProjectId = Guid.NewGuid(), MessageId = Guid.NewGuid(),
            RequesterAgentId = Guid.NewGuid(), RequesterConnectorId = Guid.NewGuid(),
            Kind = InteractionKinds.ToolApproval, Title = "固定合成审批：读取测试目录", Options = [], AllowText = false,
            Body = "读取测试目录，核对构建输出。",
            Action = new InteractionAction { Tool = "command", Summary = "固定命令 Get-ChildItem", Scope = "固定测试目录", Fingerprint = "fixed-action" },
            State = InteractionStates.Pending, Version = 3, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
            ReceiverContext = new InteractionReceiverContext { ReceiverInstanceId = Guid.NewGuid(), SessionGeneration = 7,
                SessionRequestId = Guid.NewGuid(), NativeSessionRef = "fixed-native-thread" },
            ApprovalSessionState = "current",
            Operation = withOperationScope
                ? new InteractionOperationView { OperationId = Guid.NewGuid(), SourceEventId = Guid.NewGuid(), State = "pending", ApprovedSteps = 0 }
                : null,
            ApprovalOptions = options
        };
    }

    private static FriendActivityBubbleViewModel Bubble(InteractionCardViewModel card)
    {
        var friend = new MemberViewModel("合成好友", "developer", Colors.CadetBlue, Colors.SteelBlue, Presence.Idle, "", []);
        var group = new GroupViewModel("固定审批演示", "固定合成检查", [Colors.CadetBlue, Colors.SteelBlue], [friend], new Channel());
        var bubble = new FriendActivityBubbleViewModel(group, friend, "fixed-bubble");
        bubble.UpdateState([], [], [card], null, null, [], false, new Dictionary<Guid, MessageItemViewModel>());
        return bubble;
    }

    private static Window Show(FrameworkElement content, double width, double height)
    {
        var window = new Window
        {
            Content = content, Width = width, Height = height, ShowActivated = false, ShowInTaskbar = false,
            Title = "HarnessHub synthetic approval scope entry check"
        };
        window.Show();
        Drain();
        window.UpdateLayout();
        Drain();
        return window;
    }

    private static void Invoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task Until(Func<bool> ready)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!ready()) { if (DateTime.UtcNow > until) throw new TimeoutException("Approval scope entry check timed out"); await Task.Delay(10); }
        await DrainAsync();
    }

    private static async Task DrainAsync() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Drain()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Save(Window window, string? folder, string name)
    {
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        window.UpdateLayout();
        Drain();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name));
        encoder.Save(stream);
    }

    private static void Assert(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private sealed class Channel : IMessageChannel
    {
        public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received));
    }
}
