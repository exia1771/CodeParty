using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Queries;
using static Phase1MainWindowFixture;

internal static class ComposerUsageChecks
{
    public static void Run(string? output)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try
        {
            CheckWindows(output);
            using var legacy = new Fixture(supported: false);
            using var pane = legacy.Open();
            Drain();
            Assert(!pane.Strip.IsVisible && legacy.Reads.IsEmpty, "old Hub received a branch usage request");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        Console.WriteLine("PASS: composer totals, pinned and switched branches, late reads, clear, rates, legacy and narrow layout");
    }

    private static void CheckWindows(string? output)
    {
        using var f = new Fixture();
        var hub = f.Hub;
        using var main = f.Open();
        var usage = main.Chat.ComposerUsage;
        var first = f.Next(hub.B1);
        Assert(!main.Strip.IsVisible, "pending totals shown");
        first.Reply("4.25");
        Wait(() => main.Strip.IsVisible, "main totals");
        Assert(usage.Input == "168M" && usage.Output == "170k" && usage.Currency == "¥" && usage.Cost == "34.00",
            $"unexpected totals {usage.Input} {usage.Output} {usage.Currency} {usage.Cost}");
        var singleRowHeight = main.CheckLayout(false);
        main.Save(output, "composer-usage-light.png");
        main.Window.Width = 520;
        Drain();
        main.CheckLayout(false);
        main.Save(output, "composer-usage-520.png");

        using var pinned = f.Open(hub.B2);
        var other = pinned.Chat.ComposerUsage;
        f.Next(hub.B2).Reply("1.5", partial: true);
        Wait(() => other.Cost == "12.00*", "partial cost");
        Assert(usage.Cost == "34.00" && other.Tooltip.Contains('*'), "pinned totals contaminated main");
        f.Dashboard.SelectedDisplayCurrency = "USD";
        Assert(usage.Cost == "4.25" && other.Cost == "1.50*" && usage.Currency == "$" && f.Reads.IsEmpty,
            "currency switch failed or reloaded the ledger");
        var savedNarrow = false;
        foreach (var width in new[] { 360, 520, 360, 820 })
        {
            main.Window.Width = width;
            Drain();
            var height = main.CheckLayout(width == 360);
            Assert(Math.Abs(height - singleRowHeight) < 0.5, $"resize to {width} changed card height {singleRowHeight} -> {height}");
            Assert(usage.HasUsage && usage.Cost == "4.25" && f.Reads.IsEmpty, "resize lost totals or reloaded the ledger");
            if (width == 360 && !savedNarrow)
            {
                main.Save(output, "composer-usage-narrow.png");
                savedNarrow = true;
            }
        }
        var dark = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/HarnessHub.Client;component/Themes/Palette.Dark.xaml")
        };
        Application.Current.Resources.MergedDictionaries.Add(dark);
        try
        {
            f.Dashboard.SelectedDisplayCurrency = "EUR";
            Assert(other.Currency == "€" && other.Cost == "0.75*", "EUR partial display");
            pinned.Save(output, "composer-usage-partial-dark.png");
        }
        finally { Application.Current.Resources.MergedDictionaries.Remove(dark); }

        PumpTask(main.Branches.RequestSwitchToAsync(hub.B2));
        var late = f.Next(hub.B2);
        Assert(!usage.HasUsage, "previous branch leaked during switch");
        PumpTask(main.Branches.RequestSwitchToAsync(hub.B3));
        f.Next(hub.B3).Reply(null);
        Wait(() => usage.HasUsage, "unknown amount");
        late.Reply("800");
        Drain();
        Assert(usage.Cost == "—" && other.Cost == "0.75*" && late.Token.IsCancellationRequested,
            "stale result or unknown amount rendered as zero");
        main.Save(output, "composer-usage-unknown.png");

        main.Branches.NoteHistoryCleared(hub.B1, 2);
        Assert(usage.HasUsage && f.Reads.IsEmpty, "unrelated clear invalidated current branch");
        main.Branches.NoteHistoryCleared(hub.B3, 10);
        Assert(!usage.HasUsage, "clear left totals visible");
        var beforeClear = f.Next(hub.B3);
        main.Branches.NoteHistoryCleared(hub.B3, 20);
        beforeClear.Reply("700", cutoff: 10);
        f.Next(hub.B3).Reply(null, cutoff: 20, turns: 0);
        Drain();
        Assert(!usage.HasUsage && beforeClear.Token.IsCancellationRequested, "cleared history was shown");
        PumpTask(main.Branches.RequestSwitchToAsync(hub.B1));
        f.Next(hub.B1).Reply("0", cutoff: 2);
        Wait(() => usage.Cost == "0.00", "explicit zero");
        main.Branches.NoteHistoryCleared(hub.B1, 3);
        f.Next(hub.B1).Reply("7", cutoff: 2);
        Drain();
        Assert(!usage.HasUsage, "older server cutoff accepted");
        PumpTask(main.Branches.RequestSwitchToAsync(hub.B4));
        f.Next(hub.B4).Reply("7", currency: "ZZZ");
        Wait(() => usage.HasUsage, "unknown exchange rate");
        Assert(usage.Cost == "—", "invented rate");
        PumpTask(main.Branches.RequestSwitchToAsync(hub.B5));
        f.Next(hub.B5).Reply("0.000246");
        Wait(() => usage.Cost == "0.00" && usage.Tooltip.Contains("0.000123"), "tiny converted amount lost precision");
        f.Dashboard.SelectedDisplayCurrency = "CNY";
        PumpTask(main.Branches.RequestSwitchToAsync(hub.B2));
        f.Next(hub.B2).Reply("1.235", currency: "CNY");
        Wait(() => usage.Cost == "1.24" && usage.Tooltip.Contains("1.235"), "cent rounding");
        main.Chat.Visibility = Visibility.Collapsed;
        Drain();
        Assert(!usage.HasUsage && other.Cost == "12.00*", "hidden chat kept its subscription or reset another pane");
    }

    private sealed class Fixture : IDisposable
    {
        public readonly ConversationBranchChecks.BranchHub Hub = new();
        public readonly ConcurrentQueue<Read> Reads = new();
        public readonly UsageDashboardViewModel Dashboard;
        private readonly ServiceGateway gateway;

        public Fixture(bool supported = true)
        {
            var admin = ModelSettingsServiceProxy.Make<IAdminService>((method, args) =>
            {
                if (method.Name != nameof(IAdminService.GetBranchUsageAsync)) return method.Invoke(Hub.Admin, args);
                var read = new Read((Guid)args![0]!, (Guid)args[1]!, (CancellationToken)args[2]!);
                Reads.Enqueue(read);
                return read.Result.Task;
            });
            gateway = new ServiceGateway(Hub.Queries, Hub.Commands, admin, Hub.Events, entries: new MetaEntriesView
            {
                Http = true, Mcp = true, A2a = false, EventStream = true, ConversationBranches = true, BranchUsage = supported
            });
            Dashboard = new UsageDashboardViewModel(gateway, exchangeRateProvider: new Rates());
        }

        public Pane Open(Guid? pinned = null) => new(gateway, Hub, Dashboard, pinned);

        public Read Next(Guid id)
        {
            Wait(() => !Reads.IsEmpty, "branch request");
            if (!Reads.TryDequeue(out var read) || read.Project != Hub.ProjectId || read.Branch != id)
                throw new InvalidOperationException("wrong project or branch");
            return read;
        }

        public void Dispose() => Hub.Dispose();
    }

    private sealed class Pane : IDisposable
    {
        public readonly ConversationBranchesViewModel Branches;
        public readonly Window Window;
        public readonly ChatView Chat;
        public FrameworkElement Strip => Find("ComposerUsageStrip");
        private FrameworkElement Find(string name) => (FrameworkElement)Chat.FindName(name);

        public Pane(ServiceGateway gateway, ConversationBranchChecks.BranchHub hub, UsageDashboardViewModel dashboard, Guid? pinned)
        {
            var member = ContractMapping.ToMember(hub.MemberOf("小岚"), []);
            var group = new GroupViewModel("合成会话", "", [Colors.Teal], [member], new ProjectMessageChannel(gateway, hub.ProjectId))
                { ProjectId = hub.ProjectId, MemberModelPickerProvider = _ => null };
            Branches = new ConversationBranchesViewModel(gateway, hub.ProjectId, group, pinned);
            group.SetBranches(Branches);
            Branches.ApplyProject(hub.B1, hub.Revision);
            PumpTask(Branches.EnsureListAsync());
            Chat = new ChatView { DataContext = new ChatFixture(group) { UsageDashboard = dashboard } };
            Window = new Window { Width = 820, Height = 510, Content = Chat, ShowInTaskbar = false, ShowActivated = false };
            Window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
            Window.Show();
            Drain();
        }

        public void Save(string? output, string name)
        {
            Drain();
            if (output != null) WindowComposerChecks.SaveElement((FrameworkElement)VisualTreeHelper.GetChild(Window, 0),
                output, name, crop: Find("ComposerCardHost"));
        }

        public double CheckLayout(bool narrow)
        {
            var group = ((ChatFixture)Chat.DataContext).SelectedGroup;
            group.Draft = "合成输入";
            Drain();
            Window.UpdateLayout();
            var toolbar = Find("ComposerToolbar");
            Rect Bounds(FrameworkElement element) => element.TransformToAncestor(toolbar).TransformBounds(new Rect(element.RenderSize));
            var strip = Strip.IsVisible ? Bounds(Strip) : Rect.Empty;
            var send = Find("SendButton");
            var actions = Bounds(Find("ComposerActions"));
            var card = Find("ComposerCardHost");
            var cardBounds = card.TransformToAncestor(Chat).TransformBounds(new Rect(card.RenderSize));
            var hit = Chat.InputHitTest(send.TranslatePoint(new Point(send.ActualWidth / 2, send.ActualHeight / 2), Chat)) as DependencyObject;
            Assert(hit != null && (hit == send || send.IsAncestorOf(hit)) && send.IsEnabled
                && new Rect(Chat.RenderSize).Contains(cardBounds) && Bounds(send).Right <= toolbar.ActualWidth + 1
                && Bounds(send).Bottom <= toolbar.ActualHeight + 1,
                $"clipped or obstructed: card {cardBounds}, toolbar {toolbar.RenderSize}, send {Bounds(send)}, hit {hit}");
            Assert(send.IsVisible && send.Focusable && Bounds(send).Width >= 33 && Bounds(send).Height >= 33
                && Math.Abs(toolbar.ActualHeight - actions.Height) < 0.5, "toolbar gained a row or shrank send");
            if (narrow)
                Assert(toolbar.ActualWidth < 410 && Strip.Visibility == Visibility.Collapsed && !Strip.IsVisible,
                    "narrow toolbar still reserves space for usage");
            else
                Assert(toolbar.ActualWidth >= 410 && Strip.IsVisible && !Strip.Focusable &&
                       strip.Width > 90 && strip.Height >= 12 && strip.Left >= Bounds(Find("ComposerLeftSlot")).Right &&
                       strip.Right <= actions.Left && strip.Top >= actions.Top && strip.Bottom <= actions.Bottom,
                    $"composer layout {strip}, actions {actions}, width {toolbar.ActualWidth}");
            Console.WriteLine($"Card {cardBounds}, toolbar {toolbar.RenderSize}, usage {strip}, send {Bounds(send)}");
            group.Draft = "";
            Drain();
            return cardBounds.Height;
        }

        public void Dispose()
        {
            Window.Close();
            Branches.Dispose();
        }
    }

    private sealed record Read(Guid Project, Guid Branch, CancellationToken Token)
    {
        public TaskCompletionSource<BranchUsageView> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Reply(string? amount, bool partial = false, long cutoff = 0, long turns = 2, string currency = "USD") =>
            Result.SetResult(new BranchUsageView
            {
                ProjectId = Project, BranchId = Branch, HistoryClearedAfterSeq = cutoff, TurnCount = turns,
                InputTokens = new() { Value = 168000000, Quality = "reported", Completeness = "complete" },
                OutputTokens = new() { Value = 170000, Quality = "reported", Completeness = "complete" },
                CostCompleteness = amount == null ? "unknown" : partial ? "partial" : "complete",
                CostByCurrency = amount == null ? [] : [new UsageDashboardCostSummary
                {
                    Currency = currency, Amount = amount, Quality = "reported", Source = "ledger", Completeness = "complete"
                }]
            });
    }

    private sealed class Rates : IExchangeRateProvider
    {
        public ExchangeRateSnapshot? TryReadCached() => null;
        public Task<ExchangeRateSnapshot?> GetLatestAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<ExchangeRateSnapshot?>(new(new DateOnly(2026, 12, 24), "test",
                new Dictionary<string, decimal> { ["USD"] = 2, ["CNY"] = 16, ["EUR"] = 1 }, DateTimeOffset.UtcNow));
    }

    private static void Wait(Func<bool> ready, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        do { Drain(); if (ready()) return; Thread.Sleep(5); } while (DateTime.UtcNow < deadline);
        throw new InvalidOperationException($"Timeout: {what}");
    }

    private static void Assert(bool test, string error)
    {
        if (!test) throw new InvalidOperationException(error);
    }
}
