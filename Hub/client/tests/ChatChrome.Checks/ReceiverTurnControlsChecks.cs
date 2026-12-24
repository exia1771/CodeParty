using System.Windows.Controls.Primitives;
using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Rectangle = System.Windows.Shapes.Rectangle;
using ShapePath = System.Windows.Shapes.Path;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;

internal static class ReceiverTurnControlsChecks
{
    public static void Run(string? output)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Pump(GroupAsync(output)); Pump(SingleAsync(output, true)); Pump(SingleAsync(output, false)); Pump(ExpiryAsync());
        Pump(ResumeAsync(output, true)); Pump(ResumeAsync(output, false)); Pump(ResumeFencesAsync());
        Console.WriteLine("PASS: six own thinkers keep 420px composer height, precise pause/resume scope and idempotency, authoritative cleanup/poll/idle facts, stop / continue toggle on the pill (no 思考状态 window or menu), private/task entrances and stale-turn fences");
    }
    private static async Task GroupAsync(string? output)
    {
        using var f = new Fixture(6);
        var first = f.Group.Members[0]; f.Group.Thinking.Update([first]); f.SettleThinking(); f.Group.Thinking.MessageArrived(first.AgentId!.Value, DateTimeOffset.UtcNow);
        Assert(f.Group.Thinking.IsVisible && f.Group.Thinking.Text == first.Name + " 处理中 · 原生进展未确认", "unconfirmed native turn fabricated clock or wrong text");
        f.Targets = [f.Own[0] with { ActiveTurn = f.Own[0].ActiveTurn with { NativeProgressAt = f.Own[0].ActiveTurn.StartedAt } }];
        f.Apply(); f.SettleThinking(); f.Group.Thinking.MessageArrived(first.AgentId!.Value, DateTimeOffset.UtcNow);
        Assert(f.Group.Thinking.IsVisible && f.Group.Thinking.Text.Contains("工作中", StringComparison.Ordinal) && f.Group.Thinking.Text.Contains("3 分", StringComparison.Ordinal), "progress hid active long native turn");
        f.Targets = [.. f.Own, f.Foreign]; f.Apply();
        Assert(f.Controls.Targets.Count == 6 && f.Controls.StatusRows.All(row => !row.Name.Contains("隐藏", StringComparison.Ordinal)), "task leaked across own-project boundary");
        Assert(!f.Group.MemberSummary.Contains("委托", StringComparison.Ordinal), "main group header leaked task thinking");
        var chat = new ChatView { DataContext = f.Host }; var window = Show(chat);
        try
        {
            await Until(() => ((ChatHistoryHost)chat.FindName("MessageHistory")).ActiveList is not null);
            var input = (Border)chat.FindName("InputField"); var reading = (Grid)chat.FindName("ReadingArea");
            f.Targets = [f.Own[0], f.Foreign]; f.Apply(); await Layout();
            var y = input.TranslatePoint(new Point(), chat).Y; var height = input.ActualHeight; var readingHeight = reading.ActualHeight;
            f.Targets = [.. f.Own, f.Foreign]; f.Apply(); await Layout();
            Assert(Math.Abs(input.ActualHeight - height) < .1 && Math.Abs(readingHeight - reading.ActualHeight) < 1,
                "six thinkers expanded the composer or shrank the reading space");
            Assert(chat.FindName("ActivityBar") is null, "retired bottom ActivityBar must be removed");
            Assert(!Find<Button>(chat).Any(button => Equals(button.Content, "停止思考") || Equals(button.Content, "停止请求中")), "main retained text stop controls");
            Save(window, output, "thinking-compact-six-420.png");
            var pill = f.Group.Activity.Rows.First();
            var toggle = Toggle(chat, pill);
            Assert(pill.TurnAction == "stop" && pill.TurnEnabled && toggle.IsVisible && toggle.IsEnabled && Equals(toggle.ToolTip, pill.TurnTip)
                && new ButtonAutomationPeer(toggle).GetName().Contains(pill.Name, StringComparison.Ordinal), "a thinking friend's member row lacks its stop toggle");
            await AssertNoStatusMenuAsync(chat);
            var actor = f.Own[1]; var row = f.Controls.StatusRows.Single(item => item.Name == actor.AgentName && item.HasStop);
            f.FailNext = true; row.StopCommand.Execute(null); await Until(() => !f.Controls.IsBusy && f.Controls.Error is not null);
            Assert(f.Controls.Error!.Contains(actor.AgentName, StringComparison.Ordinal) && f.Commands.Count == 1 && row.StopCommand.CanExecute(null), "uncertain stop lost actor or fabricated stop");
            await Until(() => row.StopCommand.CanExecute(null)); await Layout();
            row.StopCommand.Execute(null); await Until(() => f.Commands.Count == 2 && !f.Controls.IsBusy);
            Assert(f.Keys[0] == f.Keys[1] && f.Commands[0] == f.Commands[1], "uncertain retry changed key/payload");
            var command = f.Commands.Last();
            Assert(f.StopProjects.Last() == f.ProjectId && command.MembershipId == actor.MembershipId && command.ExpectedConnectorId == actor.ConnectorId && command.ExpectedReceiverInstanceId == actor.ReceiverInstanceId && command.ExpectedGeneration == actor.Generation && command.ExpectedExecutionId == actor.ActiveTurn.ExecutionId && command.ExpectedActionId == actor.ActiveTurn.ActionId, "stop icon lost precise execution fences");
            Assert(row.StateText.Contains("暂停请求中", StringComparison.Ordinal) && !row.StopCommand.CanExecute(null) && !row.ResumeCommand.CanExecute(null) && f.Group.Thinking.IsVisible, "requested state claimed interruption or enabled resume");
            Assert(!Find<TextBlock>(chat).Any(text => text.Text.Contains("暂停请求中", StringComparison.Ordinal) || text.Text.Contains("上次暂停结果", StringComparison.Ordinal)) && Math.Abs(input.TranslatePoint(new Point(), chat).Y - y) < .1, "stop details leaked into composer");
            f.ReceiptState = "failed"; await Until(() => row.StateText.Contains("未能暂停", StringComparison.Ordinal));
            Assert(row.StopCommand.CanExecute(null), "failed native stop cannot retry");
            await Until(() => row.StopCommand.CanExecute(null)); await Layout(); row.StopCommand.Execute(null); await Until(() => f.Commands.Count == 3 && !f.Controls.IsBusy);
            Assert(f.Keys[2] != f.Keys[1] && f.Commands[2] == f.Commands[1], "explicit retry reused failed request");
            f.ReceiptState = "requested"; f.Targets = [.. f.Own.Where(target => target.MembershipId != actor.MembershipId), f.Foreign]; f.Apply();
            Assert(f.Controls.StatusRows.Any(item => item.Name == actor.AgentName && (item.StateText.Contains("暂停请求中", StringComparison.Ordinal) || item.StateText.Contains("待接入端确认", StringComparison.Ordinal)) && !item.StateText.Contains("已暂停", StringComparison.Ordinal)), "disappeared target became fake stop");
            f.ReceiverChanged = true; f.Apply(); Assert(f.Controls.StatusRows.Any(item => item.Name == actor.AgentName && item.StateText.Contains("已更换", StringComparison.Ordinal)), "replacement lost unconfirmed state");
            f.ReceiverChanged = false; f.ReceiptState = "interrupted";
            await Until(() => f.Controls.StatusRows.Any(item => item.Name == actor.AgentName && item.StateText.Contains("已暂停", StringComparison.Ordinal)));
            Assert(f.PolledProjects.All(id => id == f.ProjectId) && f.Group.Thinking.IsVisible, "stop queried foreign task or stopped other thinkers");
            var oldCommand = row.StopCommand;
            var next = actor with { ActiveTurn = actor.ActiveTurn with { ExecutionId = Guid.NewGuid(), ActionId = "fixed-next-action" }, TurnStop = f.LastStop with { State = "interrupted" } };
            f.Targets = [.. f.Own.Select(target => target.MembershipId == actor.MembershipId ? next : target), f.Foreign]; f.Apply(); await Layout();
            var nextRow = f.Controls.StatusRows.Single(item => item.Name == actor.AgentName && item.HasStop);
            Assert(nextRow.StopCommand.CanExecute(null), "old receipt blocked next turn"); oldCommand.Execute(null); Assert(f.Commands.Count == 3, "stale row stopped replacement execution");
            f.ReceiptState = "requested"; nextRow.StopCommand.Execute(null); await Until(() => f.Commands.Count == 4 && !f.Controls.IsBusy);
            Assert(f.Commands.Last().ExpectedExecutionId == next.ActiveTurn.ExecutionId && f.Commands.Last().ExpectedActionId == next.ActiveTurn.ActionId, "next icon sent old identity");
            f.Targets = [f.Foreign]; f.Apply(); Assert(f.Controls.Targets.Count == 0 && f.Controls.StatusRows.All(item => !item.Name.Contains("隐藏", StringComparison.Ordinal)), "main group retained foreign task details");
        }
        finally { window.Close(); }
    }
    private static async Task SingleAsync(string? output, bool direct)
    {
        using var f = new Fixture(1, direct, !direct); var chat = new ChatView { DataContext = f.Host }; var window = Show(chat);
        try
        {
            await Layout(); Assert(chat.FindName("ActivityBar") is null && Toggle(chat).IsVisible, "a stoppable turn has no member row stop toggle");
            if (direct) Assert(f.Group.Members.Single().ChatStatusText == "处理中 · 原生进展未确认" && chat.FindName("DirectStatusText") is null, "private status changed or redundant header status remained");
            Assert(f.Controls.Targets.Count == 1 && f.Controls.StatusRows.All(row => !row.Name.Contains("隐藏", StringComparison.Ordinal)), "single scope leaked other task");
            Save(window, output, direct ? "thinking-private-header.png" : "thinking-task-compact.png");
            await AssertNoStatusMenuAsync(chat);
            Invoke(Toggle(chat)); await Until(() => f.Commands.Count == 1 && !f.Controls.IsBusy);
            Assert(f.Group.Activity.Rows.Single().TurnAction == "stopping" && !Toggle(chat).IsEnabled, "a sent stop did not show as pending on the toggle");
            f.ReceiptState = "interrupted"; f.Apply(); await Layout();
            var paused = f.Group.Activity.Rows.Single();
            Assert(paused is { TurnAction: "resume", Status: "paused", ListSection: MemberListSection.Paused },
                "a confirmed pause did not turn the pill's toggle into continue");
            paused.SetTurn((MemberTurnAction.None, false));
            Assert(paused.ListSection == MemberListSection.Paused, "a confirmed pause was lost while controls refreshed");
            paused.SetTurn(f.Controls.TurnFor(f.Own[0].MembershipId));
            Assert(f.Controls.IsCompactVisible && f.Controls.CompactStateText == "已暂停" && !f.Group.Thinking.IsVisible && !f.Group.Members.Single().IsBusy && f.Group.Members.Single().ChatStatusText == "已暂停", "receipt-first pause lost reopen entry or retained false thinking/busy");
            f.KeepReportedActiveWhenNoTarget = true; f.Targets = [f.Foreign]; f.Apply();
            Assert(f.Controls.IsCompactVisible && f.Controls.CompactStateText == "已暂停" && f.Controls.StatusRows.All(row => !row.StateText.Contains("不支持", StringComparison.Ordinal)), "confirmed pause was hidden or mislabeled unsupported after active target disappeared");
            f.KeepReportedActiveWhenNoTarget = false;
            var next = f.Own[0] with { ActiveTurn = f.Own[0].ActiveTurn with { ExecutionId = Guid.NewGuid(), ActionId = "fixed-after-confirmed-stop" }, TurnStop = f.LastStop with { State = "interrupted" } };
            f.Targets = [next, f.Foreign]; f.Apply(); await Layout();
            Assert(f.Controls.IsCompactVisible && f.Group.Thinking.IsVisible && f.Controls.StatusRows.Single(row => row.HasStop).StopCommand.CanExecute(null), "old receipt suppressed a new execution");
            f.ActivityOverride = ReceiverActivities.WaitingUser; f.Apply(); await Layout();
            Assert(!f.Group.Thinking.IsVisible && f.Controls.IsCompactVisible && f.Controls.CompactStateText == "等你决定" && f.Controls.StatusRows.Single(row => row.HasStop).StateText == "等你决定", "waiting native turn lost accurate entry/stop");
            Assert(f.Group.Activity.Rows.Single() is { TurnAction: "stop", TurnEnabled: true } && Toggle(chat).IsEnabled, "a turn waiting for a decision lost its stop toggle");
            f.ActivityOverride = ReceiverActivities.Responding; f.ErrorOverride = ReceiverErrorCodes.AgentUpstreamUnavailable; f.Apply();
            Assert(f.Controls.StatusRows.Single(row => row.HasStop).StateText.Contains("重试", StringComparison.Ordinal), "retrying native turn was mislabeled");
            f.ErrorOverride = null; f.Targets = [f.Foreign]; f.Apply();
            Assert(f.Controls.IsCompactVisible && f.Controls.StatusRows.Any(row => !row.HasStop && row.StateText.Contains("不支持", StringComparison.Ordinal)), "legacy responding turn lost unsupported status access");
        }
        finally { window.Close(); }
    }
    private static async Task ExpiryAsync()
    {
        using (var many = new Fixture(12))
        {
            many.Apply();
            var refreshes = 0;
            many.Controls.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ReceiverTurnControlsViewModel.CanStop)) refreshes++;
            };
            await Task.Delay(1150);
            Assert(refreshes == 0 && many.Controls.CanStop, "Unchanged controls republished a live roster on the one-second timer.");
            many.ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(150);
            many.Apply();
            refreshes = 0;
            await Task.Delay(1250);
            Assert(refreshes == 1 && !many.Controls.CanStop && !many.Controls.IsCompactVisible,
                "The expiration timer failed to publish the expired targets exactly once.");
        }
        using var f = new Fixture(1); f.ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(150); f.Apply();
        f.Controls.SetPaused(true); f.Group.Thinking.SetPaused(true); await Task.Delay(250); f.Controls.SetPaused(false); f.Group.Thinking.SetPaused(false);
        Assert(!f.Controls.IsCompactVisible && !f.Controls.CanStop && !f.Group.Thinking.IsVisible && f.Controls.StatusRows.Single(row => row.HasStop).StateText.Contains("待确认", StringComparison.Ordinal), "expired lease stayed thinking/stoppable after resume");
        f.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(1); f.Apply(); f.Controls.StopCommand.Execute(null); await Until(() => f.Commands.Count == 1 && !f.Controls.IsBusy);
        f.ExpiresAt = DateTimeOffset.UtcNow.AddMilliseconds(150); f.Apply(); f.Controls.SetPaused(true); await Task.Delay(250); f.Controls.SetPaused(false);
        Assert(f.Controls.IsCompactVisible && f.Controls.CompactStateText == "暂停待确认" && !f.Controls.CanStop, "expired pending request became fake thinking/terminal");
    }
    private static async Task ResumeAsync(string? output, bool direct)
    {
        using var f = new Fixture(1, direct, !direct);
        var chat = new ChatView { DataContext = f.Host }; var window = Show(chat);
        var suffix = direct ? "private" : "task";
        try
        {
            await Layout();
            var activeRow = f.Controls.StatusRows.Single(row => row.HasStop);
            var stalePause = activeRow.StopCommand;
            Assert(!activeRow.ResumeCommand.CanExecute(null) && f.Group.Activity.Rows.Single().TurnAction == "stop", "active native input offered continue before a pause receipt");
            Invoke(Toggle(chat));
            await Until(() => f.Commands.Count == 1 && !f.Controls.IsBusy);
            Assert(!activeRow.ResumeCommand.CanExecute(null), "pending pause offered continue");
            f.CleanupInFlight = 1; f.ConfirmPause(false); await Layout();
            var pausedRow = f.Controls.StatusRows.Single(row => row.Name == f.Own[0].AgentName);
            var play = Toggle(chat);
            Assert(f.Group.Activity.Rows.Single() is { TurnAction: "resume", ListSection: MemberListSection.Paused } &&
                play.IsVisible && !play.IsEnabled && !pausedRow.ResumeCommand.CanExecute(null),
                "cleanup pause did not keep a disabled continue toggle on the pill");
            Assert(f.Controls.IsCompactVisible && f.Controls.CompactStateText == "已暂停" && !f.Group.Thinking.IsVisible && !f.Group.Members.Single().IsBusy,
                "authoritative idle cleanup produced fake thinking or hid the paused entry");
            if (direct) Assert(f.Group.Members.Single().ChatStatusText == "已暂停", "private cleanup status hid paused state");
            Save(window, output, "thinking-pause-" + suffix + "-cleanup.png");

            var polled = f.PolledProjects.Count;
            f.CleanupInFlight = 0; f.ResumeAllowed = true; // Only the next authoritative poll enables continue.
            await Until(() => f.PolledProjects.Count > polled && f.Controls.StatusRows.Any(row => row.ResumeCommand.CanExecute(null)));
            pausedRow = f.Controls.StatusRows.Single(row => row.Name == f.Own[0].AgentName);
            await Layout(); play = Toggle(chat);
            Assert(play.IsEnabled && !f.Group.Thinking.IsVisible && f.Controls.CompactStateText == "已暂停", "resume readiness fabricated native activity");
            Save(window, output, "thinking-resume-" + suffix + "-enabled.png");

            f.FailNextResume = true; f.ResumeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleResume = pausedRow.ResumeCommand;
            Invoke(play); await Until(() => f.ResumeCommands.Count == 1 && !f.Controls.IsBusy && f.Controls.Error is not null);
            Assert(f.Controls.Error!.Contains(f.Own[0].AgentName, StringComparison.Ordinal), "uncertain resume error lost its member name");
            await Until(() => play.IsEnabled); Invoke(play); staleResume.Execute(null);
            await Until(() => f.ResumeCommands.Count == 2 && f.Controls.IsBusy);
            Assert(f.ResumeKeys[0] == f.ResumeKeys[1] && f.ResumeCommands[0] == f.ResumeCommands[1] && f.AcceptedResumeCount == 1,
                "uncertain resume retry changed key/payload or created two continuation messages");
            Assert(f.ResumeProjects.All(project => project == f.ProjectId) && f.ResumeCommands[1].StopRequestId == f.LastStop.RequestId,
                "continue lost its exact project and paused request identity");
            f.ResumeGate.TrySetResult(true); await Until(() => !f.Controls.IsBusy && f.Controls.CompactStateText == "等待回应");
            await Layout();
            Assert(!staleResume.CanExecute(null) && !f.Group.Thinking.IsVisible && !f.Group.Members.Single().IsBusy,
                "server acceptance enabled duplicate continue or fabricated thinking");
            staleResume.Execute(null); Assert(f.ResumeCommands.Count == 2 && f.AcceptedResumeCount == 1, "accepted continue was submitted again");
            if (direct) Assert(f.Controls.CompactStateText == "等待回应" && !f.Group.Members.Single().IsBusy && chat.FindName("DirectStatusText") is null, "private accepted-resume status claimed thinking or kept DirectStatusText");
            Save(window, output, "thinking-resume-" + suffix + "-waiting.png");

            var acceptedMessage = f.ResumeMessageId;
            f.ResumeMessageId = null; f.ResumeAllowed = true; f.Apply(); // Simulate one delayed pre-acceptance snapshot.
            Assert(f.Controls.StatusRows.All(row => !row.ResumeCommand.CanExecute(null)), "stale snapshot resurrected a consumed continue action");
            f.ResumeMessageId = acceptedMessage; f.ResumeAllowed = false;
            var next = f.Own[0] with { ActiveTurn = f.Own[0].ActiveTurn with { ExecutionId = Guid.NewGuid(), ActionId = "fixed-resumed-native-action", StartedAt = DateTimeOffset.UtcNow } };
            f.Targets = [next, f.Foreign]; f.ActivityOverride = null; f.Apply(); await Layout();
            Assert(f.Group.Activity.Rows.Single().ListSection == MemberListSection.Working,
                "a new execution remained in the paused section");
            Assert(f.Group.Thinking.IsVisible && f.Controls.CompactStateText == "处理中 · 原生进展未确认" && f.Controls.StatusRows.Any(row => row.StopCommand.CanExecute(null)),
                "real resumed active input did not become independently pausable");
            stalePause.Execute(null); staleResume.Execute(null);
            Assert(f.Commands.Count == 1 && f.ResumeCommands.Count == 2, "old pause/continue command acted on the resumed execution");
            Save(window, output, "thinking-resume-" + suffix + "-active.png");
            f.Targets = [f.Foreign]; f.ActivityOverride = ReceiverActivities.Idle; f.LastOutcomeAction = next.ActiveTurn.ActionId;
            f.LastOutcomeKind = ReceiverOutcomes.NoPublicReply; f.LastHandled = 101; f.Apply(); await Layout();
            Assert(!f.Controls.IsCompactVisible && !f.Group.Thinking.IsVisible && !f.Group.Members.Single().IsBusy &&
                f.Controls.StatusRows.All(row => !row.ResumeCommand.CanExecute(null)), "completed resumed input revived the old paused entry");
        }
        finally { f.ResumeGate?.TrySetResult(true); window.Close(); }
    }
    private static async Task ResumeFencesAsync()
    {
        foreach (var change in new[] { "authority", "pending", "already_finished", "failed", "offline", "expired", "membership", "connector", "instance", "generation", "consumed", "new_active", "new_idle_outcome" })
        {
            using var f = new Fixture(1);
            f.Controls.StopCommand.Execute(null); await Until(() => f.Commands.Count == 1 && !f.Controls.IsBusy);
            f.ConfirmPause(true);
            var oldResume = f.Controls.StatusRows.Single(row => row.Name == f.Own[0].AgentName).ResumeCommand;
            Assert(oldResume.CanExecute(null), "valid authoritative paused baseline cannot continue: " + change);
            switch (change)
            {
                case "authority": f.ResumeAllowed = false; break;
                case "pending": f.ReceiptState = "requested"; f.ResumeAllowed = false; break;
                case "already_finished": f.ReceiptState = "already_finished"; f.ResumeAllowed = false; break;
                case "failed": f.ReceiptState = "failed"; f.ResumeAllowed = false; break;
                case "offline": f.ReceiverStatus = ReceiverStatuses.Stopped; break;
                case "expired": f.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1); break;
                case "membership": f.MembershipChanged = true; break;
                case "connector": f.ConnectorChanged = true; break;
                case "instance": f.ReceiverChanged = true; break;
                case "generation": f.GenerationOverride = f.Own[0].Generation + 1; break;
                case "consumed": f.ResumeMessageId = Guid.NewGuid(); break;
                case "new_active": f.Targets = [f.Own[0] with { ActiveTurn = f.Own[0].ActiveTurn with { ExecutionId = Guid.NewGuid(), ActionId = "fixed-other-input" } }, f.Foreign]; f.ActivityOverride = null; break;
                case "new_idle_outcome": f.LastOutcomeAction = "fixed-other-completed-input"; f.LastHandled = 101; break;
            }
            f.Apply();
            Assert(!oldResume.CanExecute(null) && f.Controls.StatusRows.All(row => !row.ResumeCommand.CanExecute(null)), "stale or unauthorized pause remained continuable: " + change);
            oldResume.Execute(null); await Task.Yield();
            Assert(f.ResumeCommands.Count == 0, "invalid continue reached the server: " + change);
        }
    }
    /// <summary>
    /// 2026-11-07 user: “那个弹出的思考状态窗口也没啥用，我自己都不看，删了吧”: a friend's avatar (or bubble, where task chats hide
    /// avatars) menu no longer offers “查看思考状态…”. Drives the real menu.
    /// </summary>
    private static async Task AssertNoStatusMenuAsync(ChatView chat)
    {
        var group = ((IChatHost)chat.DataContext).SelectedGroup!;
        var author = group.Members.First();
        var message = group.Items.OfType<MessageItemViewModel>().FirstOrDefault(item => ReferenceEquals(item.Author, author));
        if (message is null)
        {
            message = new MessageItemViewModel(author, "固定合成好友消息", DateTimeOffset.Now);
            group.Append(message);
        }
        await Layout();
        var avatar = Find<Button>(chat).FirstOrDefault(button => button.Name == "Avatar" && ReferenceEquals(button.DataContext, message) && button.IsVisible);
        FrameworkElement owner = avatar as FrameworkElement
            ?? Find<Border>(chat).First(border => border.Name == "Bubble" && ReferenceEquals(border.DataContext, message));
        var menu = owner.ContextMenu ?? throw new InvalidOperationException("friend avatar / bubble lost its context menu");
        menu.PlacementTarget = owner;
        menu.IsOpen = true;
        await Layout();
        try
        {
            Assert(!menu.Items.OfType<MenuItem>().Any(entry => entry.Header is string header && header.Contains("思考状态", StringComparison.Ordinal)),
                "a friend menu still offers the removed 思考状态 window");
        }
        finally { menu.IsOpen = false; }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly CardClock activityClock = new();
        public readonly Guid ProjectId = Guid.NewGuid(), ForeignId = Guid.NewGuid(); public readonly ReceiverTurnTargetView[] Own; public readonly ReceiverTurnTargetView Foreign;
        public ReceiverTurnTargetView[] Targets; public readonly GroupViewModel Group; public readonly ReceiverTurnControlsViewModel Controls; public readonly MainWindowViewModel Main;
        public readonly ChatWindowViewModel Context; public readonly MutableHost Host;
        public readonly List<RequestReceiverTurnStopCommand> Commands = []; public readonly List<string> Keys = []; public readonly List<Guid> StopProjects = [], PolledProjects = [];
        public readonly List<ResumeReceiverTurnCommand> ResumeCommands = []; public readonly List<string> ResumeKeys = []; public readonly List<Guid> ResumeProjects = [];
        public bool FailNext, ReceiverChanged, KeepReportedActiveWhenNoTarget, ResumeAllowed, FailNextResume, ConnectorChanged, MembershipChanged;
        public string ReceiptState = "requested", ReceiverStatus = ReceiverStatuses.Live, LastOutcomeKind = ReceiverOutcomes.Unknown; public string? ActivityOverride, ErrorOverride, LastOutcomeAction;
        public DateTimeOffset ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10); public long? GenerationOverride; public long LastHandled = 20;
        public Guid? ResumeMessageId; public int CleanupInFlight, AcceptedResumeCount; public TaskCompletionSource<bool>? ResumeGate;
        private readonly Guid changedConnector = Guid.NewGuid(), changedMembership = Guid.NewGuid(), outcomeEvent = Guid.NewGuid();
        private readonly Dictionary<string, CommandResult<SendMessageResult>> acceptedResumes = [];
        private ReceiverTurnStopView? requested; public ReceiverTurnStopView LastStop => requested!;
        public Fixture(int count, bool direct = false, bool task = false)
        {
            var start = DateTimeOffset.UtcNow.AddMinutes(-3).AddSeconds(-2);
            Own = Enumerable.Range(0, count).Select(index => Target(ProjectId, "当前合成会话", "合成好友" + (index + 1), start)).ToArray();
            Foreign = Target(ForeignId, "不得显示的委托名称", "隐藏委托好友", start) with { RootTaskId = Guid.NewGuid() }; Targets = [.. Own, Foreign];
            var query = SearchChecksProxy.Make<IQueryService>((method, args) =>
            {
                if (method.Name != nameof(IQueryService.GetMembersAsync)) throw new NotSupportedException(method.Name);
                var id = (Guid)args![0]!; PolledProjects.Add(id); Assert(id == ProjectId, "status queried foreign task"); return Task.FromResult(new MembersResult { Members = Members() });
            });
            var admin = SearchChecksProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name == nameof(IAdminService.ResumeReceiverTurnAsync))
                    return ResumeAsync((Guid)args![0]!, (ResumeReceiverTurnCommand)args[1]!, (CommandOptions)args[2]!);
                if (method.Name != nameof(IAdminService.RequestReceiverTurnStopAsync)) throw new NotSupportedException(method.Name);
                var cmd = (RequestReceiverTurnStopCommand)args![1]!; Commands.Add(cmd); Keys.Add(((CommandOptions)args[2]!).IdempotencyKey); StopProjects.Add((Guid)args[0]!);
                if (FailNext) { FailNext = false; throw new IOException("fixed uncertain stop"); }
                requested = new ReceiverTurnStopView { RequestId = Guid.NewGuid(), MembershipId = cmd.MembershipId, ConnectorId = cmd.ExpectedConnectorId, ReceiverInstanceId = cmd.ExpectedReceiverInstanceId,
                    Generation = cmd.ExpectedGeneration, ExecutionId = cmd.ExpectedExecutionId, ActionId = cmd.ExpectedActionId, State = "requested", RequestedAt = DateTimeOffset.UtcNow };
                ReceiptState = "requested";
                return Task.FromResult(new CommandResult<ReceiverTurnStopView> { RequestId = "fixed", CommandId = Guid.NewGuid(), Data = requested });
            });
            var commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name)); var events = SearchChecksProxy.Make<IEventStreamService>((method, _) => throw new NotSupportedException(method.Name));
            var gateway = new ServiceGateway(query, commands, admin, events);
            Group = new GroupViewModel(direct ? Own[0].AgentName : task ? "合成委托详情" : "合成群聊", "", [Colors.CadetBlue, Colors.SteelBlue], Members().Select(member => ContractMapping.ToMember(member, [])).ToArray(), new Channel(), activityClock)
                { ProjectId = ProjectId, IsDirect = direct, IsTaskConversation = task, DirectAgentId = direct ? Own[0].AgentId : null };
            Group.Append(new MessageItemViewModel(null, "固定测试正文：状态详情移到新窗口，聊天空间保持不变。", DateTimeOffset.UtcNow) { MessageId = Guid.NewGuid() });
            Controls = new ReceiverTurnControlsViewModel(gateway, ProjectId) { Refresh = () => { Apply(); return Task.CompletedTask; } }; Group.SetTurnControls(Controls); Apply();
            Main = new MainWindowViewModel(new Info(), query, commands, admin, events, new AvatarStore(Path.GetTempPath())); Context = Main.AttachPopOut(Group); Host = new MutableHost(Context);
        }
        private async Task<CommandResult<SendMessageResult>> ResumeAsync(Guid project, ResumeReceiverTurnCommand command, CommandOptions options)
        {
            ResumeProjects.Add(project); ResumeCommands.Add(command); ResumeKeys.Add(options.IdempotencyKey);
            Assert(project == ProjectId && command.StopRequestId == LastStop.RequestId, "resume requested another scope or stopped input");
            if (!acceptedResumes.TryGetValue(options.IdempotencyKey, out var response))
            {
                var messageId = Guid.NewGuid(); AcceptedResumeCount++;
                response = new CommandResult<SendMessageResult> { RequestId = "fixed-resume", CommandId = Guid.NewGuid(), EventCursor = 100,
                    Data = new SendMessageResult { MessageId = messageId, ThreadId = messageId, CreatedAt = DateTimeOffset.UtcNow } };
                acceptedResumes.Add(options.IdempotencyKey, response);
            }
            ResumeMessageId = response.Data.MessageId; ResumeAllowed = false;
            if (FailNextResume) { FailNextResume = false; throw new IOException("fixed uncertain resume after server acceptance"); }
            if (ResumeGate is { } gate) await gate.Task.ConfigureAwait(false);
            return response;
        }
        public void ConfirmPause(bool canResume)
        {
            ReceiptState = "interrupted"; ResumeAllowed = canResume; Targets = [Foreign];
            ActivityOverride = ReceiverActivities.Idle; LastOutcomeAction = LastStop.ActionId; Apply();
        }
        public void Apply()
        {
            var members = Members();
            Controls.ApplySnapshot(Targets, members);
            foreach (var member in members) Group.Members.Single(mapped => mapped.AgentId == member.AgentId).UpdateReceiver(ContractMapping.ToReceiver(member));
            Group.RefreshMemberSummary();
            Group.Thinking.Update(Group.Members);
            SettleThinking();
        }
        public void SettleThinking()
        {
            activityClock.Advance(TimeSpan.FromSeconds(3));
            Group.Thinking.RefreshClock();
        }
        private MemberView[] Members() => Own.Select(original =>
        {
            var target = Targets.FirstOrDefault(item => item.ProjectId == ProjectId && item.MembershipId == original.MembershipId) ?? (KeepReportedActiveWhenNoTarget ? original : null); var matching = requested?.MembershipId == original.MembershipId;
            var stop = matching ? requested! with { State = ReceiptState, CompletedAt = ReceiptState == "requested" ? null : DateTimeOffset.UtcNow,
                CanResume = ResumeAllowed, ResumeMessageId = ResumeMessageId } : null;
            var generation = GenerationOverride ?? original.Generation;
            var workspace = new ReceiverWorkspaceReport { Generation = generation, RequestId = original.MembershipId, State = "ready" };
            return new MemberView { AgentId = original.AgentId, MembershipId = matching && MembershipChanged ? changedMembership : original.MembershipId,
                ParticipationConnectorId = matching && ConnectorChanged ? changedConnector : original.ConnectorId, Name = original.AgentName, Role = "developer", Responsibilities = "", Permissions = [], Archived = false, Version = 1, ActiveRunCount = 0,
                ActiveConnectorCount = 1, ConnectorLastSeenAt = DateTimeOffset.UtcNow,
                Workspace = new ReceiverWorkspaceView { Generation = generation, RequestId = original.MembershipId, HistoryAfterEventSeq = 0, State = "ready", Applied = workspace },
                Receiver = new ReceiverStatusView { Status = ReceiverStatus, Session = ReceiverSessionStates.Ready, Activity = ActivityOverride ?? (target is null ? ReceiverActivities.Idle : ReceiverActivities.Responding), ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = ExpiresAt,
                    ActivitySince = original.ActiveTurn.StartedAt, ActiveTurn = target?.ActiveTurn, ReceiverInstanceId = matching && ReceiverChanged ? Guid.Empty : original.ReceiverInstanceId, TurnStop = stop,
                    Workspace = workspace, LastHandledEventSeq = LastHandled,
                    LastOutcome = LastOutcomeAction is { } action ? new ReceiverOutcome { EventId = outcomeEvent, ActionId = action, Outcome = LastOutcomeKind, At = DateTimeOffset.UtcNow } : null,
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = target is not null ? 1 : CleanupInFlight, WaitingUser = 0, Failed = 0, Unknown = 0 },
                    Error = ErrorOverride is { } code ? new ReceiverError { Code = code, At = DateTimeOffset.UtcNow } : null,
                    Capabilities = new Dictionary<string, ReceiverCapability> { [ReceiverCapabilityKeys.TurnControls] = new() { State = ReceiverCapabilityStates.Supported } } } };
        }).ToArray();
        private static ReceiverTurnTargetView Target(Guid project, string title, string name, DateTimeOffset start) => new() { ProjectId = project, ProjectName = title, AgentId = Guid.NewGuid(), AgentName = name, MembershipId = Guid.NewGuid(), ConnectorId = Guid.NewGuid(), ReceiverInstanceId = Guid.NewGuid(), Generation = 3,
            ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "fixed-action-" + Guid.NewGuid().ToString("N"), StartedAt = start }, CanStop = true };
        public void Dispose() { Main.DetachPopOut(Context); Main.Shutdown(); Controls.Dispose(); Group.Thinking.Reset(); }
    }
    private sealed class MutableHost : ObservableObject, IChatHost
    {
        private readonly ChatWindowViewModel inner; private GroupViewModel group; public MutableHost(ChatWindowViewModel inner) { this.inner = inner; group = inner.SelectedGroup; }
        public GroupViewModel SelectedGroup { get => group; set => SetProperty(ref group, value); } public SettingsViewModel Settings => inner.Settings;
        public bool HasGroup => true; public bool ShowFirstRun => false; public bool IsLoading => false; public bool ShowsGroupTools => !group.IsDirect && !group.IsTaskConversation;
        public bool CanPopOut => false; public bool ShowsDirectSetup => false; public bool DirectNeedsAccess => false; public string? ServiceErrorText => null; public string? DirectSetupText => null; public string? DirectError => null; public object[] DirectConnectors => [];
        public ICommand OpenGroupSettingsCommand => inner.OpenGroupSettingsCommand; public ICommand PopOutCommand => inner.PopOutCommand; public ICommand OpenWorkspaceCommand => inner.OpenWorkspaceCommand;
        public ICommand OpenCreateGroupCommand => inner.OpenCreateGroupCommand; public ICommand RetryCommand => inner.RetryCommand; public ICommand ChooseDirectConnectorCommand => inner.ChooseDirectConnectorCommand; public ICommand SetUpDirectAccessCommand => inner.SetUpDirectAccessCommand;
    }
    private sealed class Channel : IMessageChannel { public Task<SendOutcome> SendAsync(MessageItemViewModel message) => Task.FromResult(new SendOutcome(SendState.Received)); }
    private sealed class Info : IApplicationInfoQuery { public ApplicationInfo GetApplicationInfo() => new("Synthetic", "1.0"); }
    private static Window Show(ChatView chat)
    {
        var panel = new ActivityOverflowView { Host = (IChatHost)chat.DataContext, FillsHost = true, Width = 340 };
        chat.MemberPanel = panel;
        var layout = new DockPanel();
        DockPanel.SetDock(panel, Dock.Right);
        layout.Children.Add(panel);
        layout.Children.Add(chat);
        var window = new Window { Content = layout, Width = 780, Height = 760, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        return window;
    }
    private static Button Toggle(ChatView chat, ActivityRowViewModel? row = null) =>
        Find<Button>(chat.MemberPanel!).Single(button => button.Name == "OverflowRowTurn"
            && button.DataContext is ActivityRowViewModel { HasTurn: true } item && (row is null || row == item));
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke(); private static async Task Layout() { await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); await Task.Delay(50); }
    private static async Task Until(Func<bool> condition) { for (var n = 0; n < 350 && !condition(); n++) await Task.Delay(20); Assert(condition(), "compact thinking UI timed out"); }
    private static void Pump(Task task) { var frame = new DispatcherFrame(); task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.FromCurrentSynchronizationContext()); Dispatcher.PushFrame(frame); task.GetAwaiter().GetResult(); }
    private static void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static IEnumerable<T> Find<T>(DependencyObject parent) where T : DependencyObject { for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) { var child = VisualTreeHelper.GetChild(parent, i); if (child is T found) yield return found; foreach (var nested in Find<T>(child)) yield return nested; } }
    private static void Save(Window window, string? directory, string name) { if (directory is null) return; window.UpdateLayout(); var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(bitmap)); using var file = File.Create(Path.Combine(directory, name)); png.Save(file); }
}
