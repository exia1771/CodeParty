using System.Collections.Concurrent;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Client.Views.Members;
using HarnessHub.Client.Views.Shell;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;
using static Phase1MainWindowFixture;

internal static class MemberTurnHistoryChecks
{
    public static void Run(string? screenshots)
    {
        // The standalone console entry point has no WPF synchronization context. Keep asynchronous
        // branch updates and window teardown on the same dispatcher, as in the desktop client.
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            CheckPages(screenshots);
            CheckSnapshot(screenshots);
            CheckLateReads();
            CheckPopup(screenshots);
            CheckPopupLiveRefresh();
            CheckFallback();
            CheckClearedEmptyAndReopen(screenshots);
            CheckClearedAndRetry();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Console.WriteLine("PASS: member turn history, paging, partial totals, member and branch fences, live and legacy fallback");
    }

    private static void CheckPages(string? screenshots)
    {
        using var f = new Fixture();
        var card = f.View.Card;
        var first = f.NextRead();
        Assert(!first.Query.IncludeSnapshots, "older service received an unknown query field");
        Assert(card.IsReadingHistory && card.Turns.Count == 2 && card.Turns[0].IsRunning && card.Turns[1].InputText == "101",
            "the pending request hid live and latest metrics");
        var connector = Guid.NewGuid();
        var rows = Enumerable.Range(1, 20).Select(n => Entry(connector, n)).ToArray();
        first.Result.SetResult(new MemberTurnHistoryPage { Items = rows, TotalCount = 22, NextCursor = "page-2" });
        Until(() => card.HistoryCount == 22 && card.Turns.Count == 4, "first page did not collapse to three completed turns plus the live row");
        var toggle = (Button)f.View.FindName("ToggleTurnHistoryButton");
        var more = (Button)f.View.FindName("LoadMoreTurnsButton");
        var caption = (TextBlock)f.View.FindName("TurnHistoryCaption");
        Assert(!card.HasTurnCount && card.Turns[0].IsRunning && !card.Turns.Skip(1).Any(t => t.IsRunning)
            && card.Turns[1].Key.Contains(rows[0].Turn.EntryId) && card.Turns[3].Key.Contains(rows[2].Turn.EntryId)
            && toggle.IsVisible && !more.IsVisible && caption.IsVisible && caption.Text.Contains("20/22"),
            "collapsed history, live row or scoped count is incorrect");
        Assert(card.SessionTokensCompactText == "35k"
            && ((TextBlock)f.View.FindName("TurnHistorySummary")).Text.StartsWith(Loc.F("Member.Card.HistoryTotalTurns", 22), StringComparison.Ordinal)
            && card.HistorySummary.Contains("↑ 2k")
            && card.HistorySummary.Contains("↓ 200") && card.HistorySummary.Contains("25 s")
            && !card.HistorySummary.Contains('*'), "the summary did not cover the entire loaded page");
        var latest = card.Turns[1];
        Assert(latest.CostText == "$0.48" && card.Turns[2].CostText == "$0.10"
            && latest.HasElapsed && latest.InputText == "100" && latest.OutputText == "10",
            "completed row mixed in live metrics, lost the duration or did not show two decimal places");
        ModelPickerWindowChecks.Save(f.Window, screenshots, "member-turn-history-collapsed.png");

        var rowButton = Program.Descendants<Button>(f.View).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == latest);
        Invoke(rowButton);
        Assert(latest.IsExpanded, "the completed turn did not open inline");
        var list = (ItemsControl)f.View.FindName("MemberTurnsList");
        Assert(toggle.Content is HarnessHub.Client.Controls.HubIcon { Kind: "ChevronDown" } &&
            System.Windows.Automation.AutomationProperties.GetName(toggle) == card.HistoryToggleText &&
            toggle.TranslatePoint(new Point(), f.View).Y >= list.TranslatePoint(new Point(0, list.ActualHeight), f.View).Y - 1,
            "history toggle was not a labelled icon below the list");
        Invoke(toggle);
        Assert(toggle.Content is HarnessHub.Client.Controls.HubIcon { Kind: "ChevronUp" } &&
            System.Windows.Automation.AutomationProperties.GetName(toggle) == card.HistoryToggleText,
            "expanded toggle did not update its icon and accessible name");
        Assert(card.Turns.Count == 21 && more.IsVisible && f.Reads.IsEmpty
            && ReferenceEquals(latest, card.Turns[1]) && latest.IsExpanded, "expanding lost the selected row or fetched another page");
        ModelPickerWindowChecks.Save(f.Window, screenshots, "member-turn-history-expanded.png");

        more.BringIntoView();
        Drain();
        Invoke(more);
        var failed = f.NextRead("page-2");
        failed.Result.SetException(new InvalidOperationException("synthetic page failure"));
        Until(() => card.HistoryError is not null && !card.IsReadingHistory, "next page failure did not offer a retry");
        Assert(card.Turns.Count == 21 && latest.IsExpanded && card.HistoryCount == 22,
            "a failed request for older turns discarded the first page");
        card.RetryHistoryCommand.Execute(null);
        var next = f.NextRead("page-2");
        // One overlapping row, the same EntryId at another connector, and one partial sample.
        var other = Entry(Guid.NewGuid(), 1);
        var partial = Entry(connector, 22, partial: true);
        next.Result.SetResult(new MemberTurnHistoryPage { Items = [rows[^1], other, partial], TotalCount = 22 });
        Until(() => card.Turns.Count == 23 && !more.IsVisible, "paging did not deduplicate by connector and entry ID");
        Assert(card.Turns.Select(t => t.Key).Distinct().Count() == 23 && card.Turns[^1].Key.Contains(partial.Turn.EntryId)
            && !card.Turns[^1].HasInput && !card.Turns[^1].HasElapsed && card.Turns[^1].OutputText == "10",
            "partial sample was dropped or unknown fields were shown as zero");
        Assert(card.HistoryCount == 22 && caption.Text.Contains("22") && !caption.Text.Contains('/')
            && !card.HasTurnCount && card.SessionTokensCompactText == "35k"
            && card.HistorySummary.Contains("↑ 2.1k*") && card.HistorySummary.Contains("↓ 220")
            && card.HistorySummary.Contains("26.3 s*"), "partial ledger totals were treated as session totals or included duplicates");
        Invoke(toggle);
        Assert(card.Turns.Count == 4 && card.HistoryCount == 22 && card.HistorySummary.Contains("↓ 220"),
            "collapsing discarded loaded history");
        Invoke(toggle);
        Assert(card.Turns.Count == 23 && f.Reads.IsEmpty && latest.IsExpanded, "reopening refetched history or lost row state");
    }

    private static void CheckSnapshot(string? screenshots)
    {
        using var f = new Fixture(snapshots: true);
        f.Window.Width = 360;
        var read = f.NextRead();
        Assert(read.Query.IncludeSnapshots, "snapshot-capable service did not receive the opt-in");
        var entry = Entry(Guid.NewGuid(), 1);
        const string command = "dotnet test --nologo --filter DuplicateCommandText";
        const string activeStep = "运行真实 WPF 校验与全套整窗截图";
        var row = entry with
        {
            Turn = entry.Turn with
            {
                Usage = Usage(35_329_460, 44_918) with
                    { CachedInputTokens = Counter(34_900_000), ReasoningOutputTokens = Counter(14_900) },
                TurnDurationMs = 1_488_000,
                OutputThroughput = new ReceiverOutputThroughput
                {
                    SampleId = "synthetic", TimingBasis = ReceiverTimingBases.TurnWall,
                    Scope = ReceiverThroughputScopes.Turn, TokenBasis = ReceiverTokenBases.MainLoopOutput,
                    OutputTokens = Counter(44_918), ElapsedMs = Counter(1_488_000)
                }
            },
            Snapshot = new([new(command, "completed", 10_000), new(command, "running", 10_000)],
                [new("对齐活动快照边界与历史保留", "completed"), new("气泡内历史导航与任意条目跳转", "completed"),
                 new("迁移上下文环、速率与居中收窄输入卡", "completed"), new(activeStep, "in_progress")],
                ["布局检查", "键盘回归"], 2, ["请核对窄窗口下的任务清单和命令详情。"])
        };
        read.Result.SetResult(new MemberTurnHistoryPage { Items = [row, Entry(entry.ConnectorId, 2)], TotalCount = 2 });
        Until(() => f.View.Card.HistoryCount == 2, "snapshot page did not load");
        var current = f.View.Card.Turns[1];
        var button = Program.Descendants<Button>(f.View).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == current);
        Invoke(button);
        button.BringIntoView();
        Drain();
        var labels = Program.Descendants<TextBlock>(f.View).Where(b => b.IsVisible).Select(b => b.Text).ToArray();
        Assert(new[] { "35.3M tok", "44.9k tok", "34.9M tok", "14.9k tok", "24.8 min", "30.2 tok/s", "$0.48" }
            .All(labels.Contains) && !labels.Contains("35,329,460"), "detail units or token precision are incorrect");
        Assert(labels.Contains("4/4") && labels.Contains(activeStep) &&
            !labels.Intersect([row.Snapshot.Tasks[0].Text, "布局检查", command, row.Snapshot.Messages[0]]).Any() &&
            current.DetailMetrics.Count() == 6 && labels.Count(t => t == "$0.48") == 1,
            "snapshot summary was expanded, showed the wrong step or repeated the cost");
        SaveElement(f.View, screenshots, "member-turn-snapshot-narrow.png");
        var buttons = SnapshotButtons(f.View);
        Assert(!Program.Descendants<FrameworkElement>(buttons["Tasks"]).Any(item => item.Name == "StepChevron"),
            "step summary retained a dropdown arrow");
        Assert(buttons.Count == 4 && buttons.Values.All(t => !string.IsNullOrEmpty(AutomationProperties.GetName(t))
            && t.ToolTip != null && t.IsTabStop && t.FontSize >= 13), "snapshot controls were missing or inaccessible");
        var body = Program.Descendants<Border>(f.View).Single(b => b.Name == "TurnDetailBody" && b.DataContext == current);
        var height = body.ActualHeight;
        f.Window.Activate();
        buttons["Tasks"].BringIntoView();
        Keyboard.Focus(buttons["Tasks"]);
        Drain();
        Assert(buttons["Tasks"].IsKeyboardFocused, "step summary could not receive keyboard focus");
        buttons["Tasks"].RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(buttons["Tasks"])!,
            Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        Drain();
        var plan = Records(f.View);
        Assert(!f.DetailGroup.Work.IsWatched && row.Snapshot.Tasks.All(t => Shows(plan, t.Text)) && !Shows(plan, command) &&
            Program.Descendants<TextBlock>(plan).Count(t => t.Name == "StepText") == 4, "wrong flyout step list");
        SaveElement(plan, screenshots, "member-history-plan.png");
        SaveRecords(f.View, plan, screenshots, "member-turn-steps-narrow.png");
        Escape(plan);
        Assert(f.View.SnapshotPopup.Current == null && buttons["Tasks"].IsKeyboardFocused && f.Window.IsVisible,
            "Escape failed to dismiss the step popup and restore the trigger");
        Invoke(buttons["Terminal"]);
        var commands = Records(f.View);
        SaveRecords(f.View, commands, screenshots, "member-turn-tools-narrow.png");
        Assert(ExpandCommand(commands, 1).Text == command && !Shows(commands, activeStep) && !f.DetailGroup.Work.IsWatched
            && ((ActivityFlyoutViewModel)commands.DataContext).DisplayItems is [{ IsExpanded: false }, { IsExpanded: true, IsRunning: false }],
            "command popup was not scoped to a single saved item");
        SaveElement(commands, screenshots, "member-history-command-expanded.png");
        SaveRecords(f.View, commands, screenshots, "member-turn-commands-narrow.png");
        Invoke(buttons["Bot"]);
        var agents = Records(f.View);
        Assert(Shows(agents, "布局检查") && Shows(agents, "键盘回归") && !commands.IsVisible, "wrong subagent popup");
        SaveRecords(f.View, agents, screenshots, "member-turn-agents-narrow.png");
        Invoke((Button)agents.FindName("FlyoutClose"));
        Assert(f.View.SnapshotPopup.Current == null && buttons["Bot"].IsKeyboardFocused, "close did not restore its trigger");
        Invoke(buttons["Bot"]);
        Records(f.View);
        Invoke(buttons["Bot"]);
        Assert(f.View.SnapshotPopup.Current == null, "same trigger did not dismiss its popup");
        Invoke(buttons["Chat"]);
        var messages = Records(f.View);
        Assert(Program.Descendants<TextBox>(messages).Any(t => t.Name == "QuoteSourceText" && t.Text == row.Snapshot.Messages[0] && t.IsReadOnly)
            && !Shows(messages, "布局检查") && current.IsExpanded && f.Reads.IsEmpty
            && body.ActualHeight == height && !Shows(f.View, row.Snapshot.Messages[0]), "popup expanded the row or reloaded data");
        SaveRecords(f.View, messages, screenshots, "member-turn-messages-narrow.png");
        Invoke(button);
        Assert(f.View.SnapshotPopup.Current == null, "collapsing a turn left its popup on screen");
        var old = f.View.Card.Turns[2];
        Invoke(Program.Descendants<Button>(f.View).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == old));
        Assert(old.IsExpanded && old.DetailMetrics.Any() && old.SnapshotPlan == null && old.SnapshotMetrics.Count == 0 &&
            !Program.Descendants<TextBlock>(f.View).Any(b => b.IsVisible && b.Text.Contains("布局检查")),
            "legacy usage was hidden or inherited another turn's snapshot");
        Invoke(button);
        Invoke(SnapshotButtons(f.View)["Chat"]);
        Records(f.View);
        PumpTask(f.Branches.RequestSwitchToAsync(f.Hub.B2));
        Until(() => f.View.SnapshotPopup.Current == null && !SnapshotButtons(f.View).Any(), "branch switch left old snapshot open");
    }

    private static void CheckLateReads()
    {
        using var f = new Fixture();
        var previousMember = f.NextRead();
        f.DetailMember = f.DetailGroup.Members[1];
        var connector = Guid.NewGuid();
        var firstPage = Enumerable.Range(1, 20).Select(i => Entry(connector, i)).ToArray();
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = firstPage, TotalCount = 21, NextCursor = "older" });
        Until(() => f.View.Card.CanToggleHistory, "second member did not load");
        f.View.Card.ToggleHistoryCommand.Execute(null);
        f.View.Card.MoreHistoryCommand.Execute(null);
        var previousBranch = f.NextRead("older");
        Assert(previousMember.Token.IsCancellationRequested, "switching member left the previous request active");
        PumpTask(f.Branches.RequestSwitchToAsync(f.Hub.B2));
        Assert(f.Branches.ViewedBranchId == f.Hub.B2 && previousBranch.Token.IsCancellationRequested,
            "switching the viewed branch left the old read active");
        var current = f.NextRead();
        var only = Entry(Guid.NewGuid(), 42, partial: true);
        current.Result.SetResult(new MemberTurnHistoryPage { Items = [only], TotalCount = 1 });
        var card = f.View.Card;
        Until(() => card.HistoryCount == 1 && card.Turns.Count == 1, "the new member's branch history did not load");
        previousBranch.Result.SetResult(new MemberTurnHistoryPage { Items = [Entry(Guid.NewGuid(), 43)], TotalCount = 1 });
        previousMember.Result.SetResult(new MemberTurnHistoryPage { Items = [Entry(Guid.NewGuid(), 44)], TotalCount = 1 });
        Drain();
        Assert(card.Turns.Single().Key.Contains(only.Turn.EntryId)
            && card.HistorySummary == $"{Loc.F("Member.Card.HistoryTotalTurns", 1)}   ↓ 10",
            "late results crossed scope or missing input and duration appeared as zero");

        f.DetailMember = ContractMapping.ToMember(f.Hub.MemberOf("小岚") with { MembershipId = Guid.NewGuid() }, []);
        Drain();
        Assert(!card.IsReadingHistory && f.Reads.IsEmpty && card.HistoryCount == 0,
            "the same agent under a stale membership could read this group's history");
        f.DetailMember = f.DetailGroup.Members[0];
        var closing = f.NextRead();
        Assert(!card.Turns.Any(t => t.Key.Contains(only.Turn.EntryId)), "previous member's row remained while loading");
        f.Window.ForceClose();
        Drain();
        Assert(closing.Token.IsCancellationRequested, "unloading the card left the history read active");
        closing.Result.SetResult(new MemberTurnHistoryPage { Items = [only], TotalCount = 1 });
        Drain();
        Assert(!card.Turns.Any(t => t.Key.Contains(only.Turn.EntryId)), "a closed card accepted a late result");
    }

    private static void CheckPopup(string? screenshots)
    {
        using var f = new Fixture(snapshots: true);
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [], TotalCount = 0 });
        Until(() => !f.View.Card.IsReadingHistory, "fixture header did not settle");
        f.Window.Activate();
        Drain();
        using var popup = new MemberDetailPopupHost();
        var anchor = (FrameworkElement)f.View.FindName("MemberNameText");
        Assert(popup.Open(f.Window, f, f.DetailGroup, f.DetailMember, anchor), "could not open member popup");
        var view = popup.DetailContent!;
        var connector = Guid.NewGuid();
        var entries = Enumerable.Range(1, 5).Select(i => Entry(connector, i, partial: i == 2)).ToArray();
        entries[0] = entries[0] with { Snapshot = new([new("git log", "completed", 350)], [], [], 3, []) };
        entries[1] = entries[1] with { Snapshot = new([new("git diff", "completed", 150)], [], [], null,
            Enumerable.Range(1, 24).Select(i => $"Synthetic item {i} " + new string('x', 75)).ToArray()) };
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = entries, TotalCount = entries.Length });
        Until(() => view.Card.CanToggleHistory, "avatar popup history did not load");
        var toggle = (Button)view.FindName("ToggleTurnHistoryButton");
        toggle.BringIntoView();
        Drain();
        Keyboard.Focus(toggle);
        Assert(toggle.IsKeyboardFocusWithin,
            $"history toggle could not receive keyboard focus (open={popup.IsOpen}, active={f.Window.IsActive}, visible={toggle.IsVisible}, enabled={toggle.IsEnabled}, focusable={toggle.Focusable})");
        Invoke(toggle);
        Assert(popup.IsOpen && view.Card.Turns.Count == 6 && !view.Card.Turns[2].HasElapsed &&
            Program.Descendants<ScrollViewer>(view).Count(item => item.IsVisible) == 1,
            "history expansion closed the avatar popup, invented elapsed time or added scrolling");
        SaveElement(popup.ContentElement!, screenshots, "member-turns-popup.png");
        Invoke(Program.Descendants<Button>(view).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == view.Card.Turns[1]));
        var agents = SnapshotButtons(view)["Bot"];
        agents.BringIntoView();
        Invoke(agents);
        var card = Records(view);
        Assert(popup.IsOpen && Shows(card, Loc.F("Member.Card.UnnamedAgents", 3)),
            "count-only launch records were lost or closed the popup");
        Escape(card);
        Assert(popup.IsOpen && agents.IsKeyboardFocused && view.SnapshotPopup.Current == null, "inner Escape closed the avatar");
        var terminal = SnapshotButtons(view)["Terminal"];
        Invoke(terminal);
        var command = ExpandCommand(Records(view));
        command.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        command.Focus();
        command.SelectAll();
        Drain();
        Assert(command.IsReadOnly && command.SelectedText == "git log" && popup.IsOpen && view.SnapshotPopup.Current?.IsOpen == true,
            "selecting read-only command content closed the parent popup");
        var details = Program.Descendants<Border>(view).Single(b => b.Name == "TurnDetailBody" && b.IsVisible);
        details.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Mouse.PreviewMouseDownEvent });
        Drain();
        Assert(popup.IsOpen && view.SnapshotPopup.Current == null && terminal.IsKeyboardFocused,
            "clicking the parent detail should only close the command flyout and return focus");
        Invoke(terminal);
        command = ExpandCommand(Records(view));
        Escape(command);
        Assert(popup.IsOpen && terminal.IsKeyboardFocused, "Escape did not return from command content");
        Invoke(terminal);
        Invoke(Program.Descendants<Button>(view).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == view.Card.Turns[2]));
        Assert(view.SnapshotPopup.Current == null && popup.IsOpen,
            $"wrong popup state on row change: inner={view.SnapshotPopup.Current?.IsOpen}, outer={popup.IsOpen}");
        var other = Program.Descendants<Button>(view).Last(b => b.IsVisible && b.DataContext is MemberDetailTurnViewModel.Section { Icon: "Terminal" });
        Invoke(other);
        Assert(ExpandCommand(Records(view)).Text == "git diff",
            "two native turns shared command content");
        Invoke(SnapshotButtons(view)["Chat"]);
        var longCard = Records(view);
        var scroll = (ScrollViewer)longCard.FindName("RecordScroll");
        scroll.ScrollToBottom();
        Drain();
        Assert(scroll.ScrollableHeight > 0 && scroll.VerticalOffset > 0 && scroll.ScrollableWidth == 0 && popup.IsOpen,
            "long records did not stay within a single scrollable card");
        var previous = AppLocalization.Current.Choice;
        var palette = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(palette);
        try
        {
            AppLocalization.Current.Apply(LanguageChoice.EnUs);
            Drain();
            Assert(view.SnapshotPopup.Current == null, "stale localized popup survived a language switch");
            Assert(popup.IsOpen && SnapshotButtons(view).ContainsKey("Bot"),
                $"language switch detached records: outer={popup.IsOpen}, turns={view.Card.Turns.Count}, expanded={view.Card.Turns.Count(t => t.IsExpanded)}, buttons={SnapshotButtons(view).Count}, focus={Keyboard.FocusedElement?.GetType().Name}");
            Invoke(SnapshotButtons(view)["Bot"]);
            var translated = Records(view);
            Assert(Shows(translated, Loc.F("Member.Card.UnnamedAgents", 3)), "count-only record was not localized");
            SaveRecords(view, translated, screenshots, "member-turn-popup-dark-en.png");
            Escape(translated);
            Assert(view.Card.HistoryCaption.Contains("branch", StringComparison.OrdinalIgnoreCase)
                && view.Card.HistorySummary.StartsWith("Turns 5", StringComparison.Ordinal)
                && view.Card.HistoryCount == 5 && view.Card.Turns.Count == 6 && f.Reads.IsEmpty,
                "language switch reloaded the ledger, lost expansion or did not translate the caption");
            SaveElement(popup.ContentElement!, screenshots, "member-turns-popup-dark-en.png");
            Escape(popup.ContentElement!);
            Assert(!popup.IsOpen, "second Escape did not close the avatar popup");
        }
        finally
        {
            AppLocalization.Current.Apply(previous);
            Application.Current.Resources.MergedDictionaries.Remove(palette);
            popup.Close(restoreFocus: false);
        }
    }

    private static void AssertCleared(MemberDetailCardViewModel card, string context)
    {
        Assert(card.HistoryCount == 0 && card.HistorySummary.Length == 0 && card.HistoryCaption == Loc.T("Member.Card.TurnRunning")
            && card.Turns.Count == 1 && card.Turns[0].IsRunning && card.SessionTokensCompactText == "35k",
            $"cleared branch leaked the last runtime turn or lost live/session metrics ({context})");
    }

    private static void CheckPopupLiveRefresh()
    {
        using var f = new Fixture(snapshots: true);
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [], TotalCount = 0 });
        Until(() => !f.View.Card.IsReadingHistory, "fixture header did not settle");
        f.Window.Activate();
        Drain();
        using var popup = new MemberDetailPopupHost();
        var anchor = (FrameworkElement)f.View.FindName("MemberNameText");
        Assert(popup.Open(f.Window, f, f.DetailGroup, f.DetailMember, anchor), "could not open the live member card");
        var view = popup.DetailContent!;
        var connector = Guid.NewGuid();
        var entry = Entry(connector, 1);
        MemberTurnUsageView HistoryEntry() => entry with { Snapshot = new([new("git status", "completed", 350)], [], [], null, []) };
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [HistoryEntry()], TotalCount = 1 });
        Until(() => view.Card.Turns.Count == 2, "live and completed rows did not load");
        var completed = view.Card.Turns[1];
        Invoke(Program.Descendants<Button>(view).Single(b => b.Name == "CompletedTurnButton" && b.DataContext == completed));
        var terminal = SnapshotButtons(view)["Terminal"];
        Invoke(terminal);
        var records = Records(view);
        var command = ExpandCommand(records);
        Keyboard.Focus(command);
        command.SelectAll();
        Drain();
        Assert(command.IsKeyboardFocused && popup.IsOpen, "could not focus the completed command while the friend was active");

        var now = DateTimeOffset.UtcNow;
        f.DetailMember.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
        {
            Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready,
            Activity = ReceiverActivities.Idle,
            ReportedAt = now, ExpiresAt = now.AddMinutes(5)
        }, true, now));
        // Both the fixture window and its avatar popup observe the completion.
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [HistoryEntry()], TotalCount = 1 });
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [HistoryEntry()], TotalCount = 1 });
        Until(() => !view.Card.IsReadingHistory && !f.View.Card.IsReadingHistory, "completion refresh did not settle");
        Assert(popup.IsOpen && view.Card.Turns.SingleOrDefault() == completed
            && ReferenceEquals(SnapshotButtons(view)["Terminal"], terminal)
            && ReferenceEquals(view.SnapshotPopup.Current?.Child, records)
            && command.IsKeyboardFocused && command.SelectedText == "git status",
            "the live turn ending or the refreshed ledger dismissed the inspected historical command");
    }

    private static void CheckClearedEmptyAndReopen(string? screenshots)
    {
        var empty = new MemberTurnHistoryPage { Items = [], TotalCount = 0 };
        using var f = new Fixture();
        var card = f.View.Card;
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [Entry(Guid.NewGuid(), 1)], TotalCount = 1 });
        Until(() => card.HistoryCount == 1, "first history read failed");
        f.Branches.NoteHistoryCleared(f.Hub.B1, 20);
        f.NextRead().Result.SetResult(empty);
        Until(() => !card.IsReadingHistory, "empty page after clearing history did not settle");
        AssertCleared(card, "empty page");
        f.Window.Activate();
        Drain();
        using var popup = new MemberDetailPopupHost();
        var anchor = (FrameworkElement)f.View.FindName("MemberNameText");
        Assert(popup.Open(f.Window, f, f.DetailGroup, f.DetailMember, anchor), "could not reopen a cleared member card");
        var reopened = popup.DetailContent!.Card;
        var reload = f.NextRead();
        AssertCleared(reopened, "reopening before the response");
        reload.Result.SetResult(empty);
        Until(() => !reopened.IsReadingHistory, "reopened empty page did not settle");
        AssertCleared(reopened, "reopened empty page");
        SaveElement(popup.ContentElement!, screenshots, "member-turns-cleared.png");
        popup.Close(restoreFocus: false);
        Drain();

        PumpTask(f.Branches.RequestSwitchToAsync(f.Hub.B2));
        f.NextRead().Result.SetResult(empty);
        Until(() => !card.IsReadingHistory, "uncleared branch did not settle");
        Assert(card.Turns.Count == 2 && card.Turns[1].InputText == "101", "clear boundary leaked to a different branch");
        PumpTask(f.Branches.RequestSwitchToAsync(f.Hub.B1));
        f.NextRead().Result.SetResult(empty);
        Until(() => !card.IsReadingHistory, "return to cleared branch did not settle");
        AssertCleared(card, "after returning to the branch");

        using var restored = new Fixture(cleared: true);
        restored.NextRead().Result.SetResult(empty);
        Until(() => !restored.View.Card.IsReadingHistory, "restored branch did not settle");
        AssertCleared(restored.View.Card, "initial branch list carried a clear boundary");
    }

    private static void CheckClearedAndRetry()
    {
        using var f = new Fixture();
        var card = f.View.Card;
        var row = Entry(Guid.NewGuid(), 5);
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [row], TotalCount = 1 });
        Until(() => card.HistoryCount == 1, "first history read failed");
        f.Branches.NoteHistoryCleared(f.Hub.B2, 10);
        Assert(f.Reads.IsEmpty && card.HistoryCount == 1, "an unrelated history clear reset the current branch");
        f.Branches.NoteHistoryCleared(f.Hub.B1, 12);
        var refresh = f.NextRead();
        Assert(card.HistoryCount == 0 && card.Turns.All(t => !t.Key.Contains(row.Turn.EntryId)),
            "cleared rows remained visible during reload");
        refresh.Result.SetException(new InvalidOperationException("synthetic fixed failure"));
        Until(() => card.HistoryError is not null && !card.IsReadingHistory, "read failure did not offer retry");
        AssertCleared(card, "failed read after clear");
        card.RetryHistoryCommand.Execute(null);
        var missing = row with { Turn = row.Turn with { Cost = null, TurnDurationMs = null } };
        f.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [missing], TotalCount = 1 });
        Until(() => card.HistoryCount == 1 && card.HistoryError is null, "retry did not restore the card");
        Assert(!card.Turns[^1].HasCost && !card.Turns[^1].HasElapsed
            && card.HistorySummary == $"{Loc.F("Member.Card.HistoryTotalTurns", 1)}   ↑ 100   ↓ 10",
            "missing cost or duration was rendered as zero");
    }

    private static void CheckFallback()
    {
        using var legacy = new Fixture(supported: false);
        var card = legacy.View.Card;
        Assert(legacy.Reads.IsEmpty && !card.HasTurnCount && card.Turns.Count == 2 && card.Turns[0].IsRunning
            && card.Turns[1].InputText == "101" && card.SessionTokensCompactText == "35k",
            "legacy Hub was queried or lost live/latest fallback");
        legacy.Branches.NoteHistoryCleared(legacy.Hub.B1, 20);
        AssertCleared(card, "legacy service after clear");
        Assert(legacy.Reads.IsEmpty, "clearing a legacy branch attempted the new RPC");
        using var empty = new Fixture();
        empty.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [], TotalCount = 0 });
        Until(() => !empty.View.Card.IsReadingHistory, "empty history stayed pending");
        Assert(empty.View.Card.Turns.Count == 2 && empty.View.Card.Turns[1].InputText == "101"
            && !((Button)empty.View.FindName("ToggleTurnHistoryButton")).IsVisible,
            "empty history should retain the real latest turn without paging controls");

        // A refreshed branch snapshot can reveal a clear that this window missed while disconnected.
        var index = empty.Hub.Branches.FindIndex(item => item.BranchId == empty.Hub.B1);
        empty.Hub.Branches[index] = empty.Hub.Branches[index] with { HistoryClearedAfterSeq = 30 };
        PumpTask(empty.Branches.RefreshAsync());
        empty.NextRead().Result.SetResult(new MemberTurnHistoryPage { Items = [], TotalCount = 0 });
        Until(() => !empty.View.Card.IsReadingHistory, "history did not refresh after a new branch clear point");
        AssertCleared(empty.View.Card, "refreshed branch list");
    }

    private static MemberTurnUsageView Entry(Guid connector, int index, bool partial = false)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-index);
        var cost = new ReceiverCostEstimate
        {
            Amounts = [new ReceiverCostAmount { Currency = "USD", Amount = index == 1 ? "0.476" : "0.100" }],
            Completeness = "complete", Quality = "estimated", Source = "receiver.configured_prices"
        };
        return new MemberTurnUsageView(connector, new ChatActivityUsageView(index.ToString("x64"), at, at, null,
            Usage(partial ? null : 100, 10), partial ? null : 1250, null, cost));
    }

    private static ReceiverRuntimeUsage Usage(long? input, long output) => new()
    {
        Coverage = "self", InputTokens = Counter(input), OutputTokens = Counter(output),
        CachedInputTokens = Counter(input is null ? null : 30), ReasoningOutputTokens = Counter(2)
    };

    private static CounterValue Counter(long? value) => new()
    {
        Value = value, Quality = value is null ? MetricQuality.Unknown : MetricQuality.Reported, Source = "synthetic"
    };

    private sealed record Read(Guid ProjectId, Guid BranchId, Guid MembershipId, MemberTurnHistoryQuery Query, CancellationToken Token)
    {
        // Ignore cancellation in the fake service so stale responses reach the client's completion path.
        public TaskCompletionSource<MemberTurnHistoryPage> Result { get; } = new();
    }

    private sealed class Fixture : ObservableObject, IDisposable
    {
        public ConversationBranchChecks.BranchHub Hub { get; } = new();
        public ConcurrentQueue<Read> Reads { get; } = new();
        public ConversationBranchesViewModel Branches { get; }
        public GroupViewModel DetailGroup { get; }
        public MemberDetailView View { get; } = new();
        public DialogHostWindow Window { get; }
        public bool CanRemoveDetailMember => false;
        public string? DetailError => null;
        public ICommand OpenContextFriendEditorCommand { get; } = new RelayCommand(() => { });
        private MemberViewModel member;
        public MemberViewModel DetailMember { get => member; set => SetProperty(ref member, value); }

        public Fixture(bool supported = true, bool cleared = false, bool snapshots = false)
        {
            if (cleared)
            {
                var index = Hub.Branches.FindIndex(item => item.BranchId == Hub.B1);
                Hub.Branches[index] = Hub.Branches[index] with { HistoryClearedAfterSeq = 20 };
            }
            var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name != nameof(IAdminService.GetMemberTurnHistoryAsync)) return method.Invoke(Hub.Admin, args);
                var read = new Read((Guid)args![0]!, (Guid)args[1]!, (Guid)args[2]!, (MemberTurnHistoryQuery)args[3]!, (CancellationToken)args[4]!);
                Reads.Enqueue(read);
                return read.Result.Task;
            });
            var gateway = new ServiceGateway(Hub.Queries, Hub.Commands, admin, Hub.Events, entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, ConversationBranches = true, MemberTurnHistory = supported,
                MemberTurnSnapshots = snapshots
            });
            member = ContractMapping.ToMember(Hub.MemberOf("小岚"), []);
            var other = ContractMapping.ToMember(Hub.MemberOf("阿澈"), []);
            var now = DateTimeOffset.UtcNow;
            member.UpdateReceiver(ReceiverStatusViewModel.From(new ReceiverStatusView
            {
                Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Responding,
                ActiveTurn = new ReceiverActiveTurn { ExecutionId = Guid.NewGuid(), ActionId = "active", StartedAt = now.AddSeconds(-15) },
                Runtime = new ReceiverRuntime { Usage = Usage(101, 17), SessionUsage = Usage(33_000, 2_000), ObservedAt = now },
                ReportedAt = now, ExpiresAt = now.AddMinutes(5)
            }, true, now));
            DetailGroup = new GroupViewModel("合成会话", "", [Colors.Teal], [member, other], new ProjectMessageChannel(gateway, Hub.ProjectId))
            {
                ProjectId = Hub.ProjectId
            };
            Branches = new ConversationBranchesViewModel(gateway, Hub.ProjectId, DetailGroup);
            DetailGroup.SetBranches(Branches);
            Branches.ApplyProject(Hub.B1, Hub.Revision);
            PumpTask(Branches.EnsureListAsync());
            Assert(Branches.ViewedBranchId == Hub.B1 && Reads.IsEmpty, "history was fetched before the card opened");
            Window = new DialogHostWindow(null, Loc.T("Shell.0119"), View, this, 432, 640, 360, 380)
            {
                ShowInTaskbar = false, ShowActivated = false
            };
            Window.Show();
            Drain();
        }

        public Read NextRead(string? cursor = null)
        {
            Until(() => !Reads.IsEmpty, "missing desktop history request");
            if (!Reads.TryDequeue(out var read)) throw new InvalidOperationException("missing history request");
            Assert(read.ProjectId == Hub.ProjectId && read.BranchId == Branches.ViewedBranchId
                && read.MembershipId == DetailMember.MembershipId && read.Query.Limit == 20 && read.Query.Before == cursor,
                "history request used the wrong member, branch or page");
            return read;
        }

        public void Dispose()
        {
            Window.ForceClose();
            DetailGroup.SetBranches(null);
            Branches.Dispose();
            Hub.Dispose();
            Drain();
        }
    }

    private static Dictionary<string, Button> SnapshotButtons(MemberDetailView view) =>
        Program.Descendants<Button>(view).Where(b => b.IsVisible && b.DataContext is MemberDetailTurnViewModel.Section)
            .GroupBy(b => ((MemberDetailTurnViewModel.Section)b.DataContext).Icon).ToDictionary(g => g.Key, g => g.First());

    private static TextBox ExpandCommand(ActivityFlyoutView panel, int index = 0)
    {
        var item = ((ActivityFlyoutViewModel)panel.DataContext).DisplayItems[index];
        Assert(!item.IsRunning && !item.IsExpanded && item.TimeTip == null && string.IsNullOrEmpty(item.OffsetText),
            "native command invented live state or a recorded start time");
        var toggle = Program.Descendants<ToggleButton>(panel).Single(b => b.Name == "RowToggle" && b.DataContext == item);
        ((IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle)!).Toggle();
        Drain();
        Assert(item.IsExpanded && Program.Descendants<FrameworkElement>(panel).Any(t => t.Name == "StatusIcon"),
            "shared command timeline did not expand with its status icon");
        return Program.Descendants<TextBox>(panel).Single(b => b.Name == "CommandText");
    }

    private static ActivityFlyoutView Records(MemberDetailView view)
    {
        Until(() => view.SnapshotPopup.Current is { IsOpen: true, Child.IsVisible: true }, "snapshot popup did not open");
        var card = (ActivityFlyoutView)view.SnapshotPopup.Current!.Child;
        Assert(card is { DataContext: ActivityFlyoutViewModel { IsTurnSnapshot: true, IsHistoricalRound: true, CanPopOut: false } }
            && card.ActualWidth > 0 && card.ActualWidth <= view.ActualWidth + 1 && card.ActualHeight <= 662 &&
            ((Button)card.FindName("FlyoutClose")).IsVisible && !((Button)card.FindName("FlyoutPopOut")).IsVisible &&
            ((FrameworkElement)card.FindName("FlyoutIdentity")).ContextMenu == null, "expected one read-only activity flyout");
        return card;
    }

    // Popup windows use separate presentation sources. Render only the two synthetic visuals at
    // their actual relative positions, without capturing any surrounding desktop content.
    private static void SaveRecords(MemberDetailView view, FrameworkElement card, string? directory, string name)
    {
        var origin = view.PointFromScreen(card.PointToScreen(default));
        Assert(origin.X >= -1 && origin.X + card.ActualWidth <= view.ActualWidth + 1,
            $"popup spilled outside the narrow card: {origin.X} + {card.ActualWidth} / {view.ActualWidth}");
        if (directory == null) return;
        var top = Math.Min(0, origin.Y);
        var bounds = new Size(view.ActualWidth, Math.Max(view.ActualHeight, origin.Y + card.ActualHeight) - top);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle((Brush)view.FindResource("Brush.Surface.ReadingSolid"), null, new Rect(bounds));
            void Draw(FrameworkElement element, double left, double y, double margin)
            {
                // Include popup shadows outside the bounds without scaling down the UI.
                var box = new Rect(element.RenderSize);
                box.Inflate(margin, margin);
                var brush = new VisualBrush(element) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = box };
                box.Offset(Math.Round(left), Math.Round(y));
                dc.DrawRectangle(brush, null, box);
            }
            Draw(view, 0, -top, 0);
            Draw(card, origin.X, origin.Y - top, 32);
        }
        var image = new RenderTargetBitmap((int)Math.Ceiling(bounds.Width), (int)Math.Ceiling(bounds.Height), 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var output = System.IO.File.Create(System.IO.Path.Combine(directory, name));
        encoder.Save(output);
    }

    private static bool Shows(FrameworkElement root, string text) =>
        Program.Descendants<TextBlock>(root).Any(t => t.IsVisible && t.Text == text);

    private static void Escape(FrameworkElement target)
    {
        if (target is ActivityFlyoutView panel) target = (Button)panel.FindName("FlyoutClose");
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target)!,
            Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        Drain();
    }

    private static void Invoke(Button button)
    {
        Assert(button.IsEnabled && button.IsVisible, $"{button.Name} is unavailable");
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();
        Drain();
    }

    private static void Until(Func<bool> condition, string reason)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(6)) throw new TimeoutException(reason);
            Drain();
            Thread.Sleep(1);
        }
        Drain();
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
