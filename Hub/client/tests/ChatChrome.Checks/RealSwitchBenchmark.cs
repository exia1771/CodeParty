using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using HarnessHub.Client.Behaviors;
using HarnessHub.Client.Controls;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Views;
using HarnessHub.Client.Views.Chat;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Security;

/// <summary>
/// Real-entry synthetic switch measurement: MainWindowViewModel rail selection → ProjectConnection →
/// first history screen, including a group↔direct pair, warm returns and rapid ABA switching.
/// Synthetic data only; no user database or real service.
/// </summary>
internal static class RealSwitchBenchmark
{
    public static int Run()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        var frame = new DispatcherFrame();
        var task = RunAsync();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
        return 0;
    }

    private static async Task RunAsync()
    {
        var dir = Path.Combine(Path.GetTempPath(), "HarnessHub-real-switch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var fixture = new SwitchFixture();
        var model = new MainWindowViewModel(new Info(), fixture.Queries, fixture.Commands, fixture.Admin, fixture.Events, new AvatarStore(dir));
        var window = new MainWindow(model) { Width = 1180, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            await UntilAsync(() => !model.IsLoading && model.Groups.Count == 2 && model.SelectedGroup is { IsHistoryLoading: false }, 20000);
            var chat = (ChatView)window.FindName("ChatView")!;
            var history = (ChatHistoryHost)chat.FindName("MessageHistory")!;
            await UntilAsync(() => !history.IsPreparing, 20000);
            var group = model.Groups[0];
            var direct = model.Groups[1];
            if (group.IsDirect || !direct.IsDirect) throw new InvalidOperationException("fixture did not create one group and one direct conversation");

            var coldDirect = await MeasureAsync(model, history, direct, "cold group→direct");
            var warmGroup = await MeasureAsync(model, history, group, "warm direct→group");
            var coldAgain = await MeasureAsync(model, history, direct, "cold return group→direct");

            var rapid = await RapidAsync(model, history, group, direct);

            Console.WriteLine("real_switch "
                + $"cold_direct_ms={coldDirect.VisibleMs:F1} cold_direct_setter_ms={coldDirect.SetterMs:F1} cold_direct_idle_ms={coldDirect.IdleMs:F1} cold_direct_gap_ms={coldDirect.MaxGapMs:F1} "
                + $"warm_group_ms={warmGroup.VisibleMs:F1} warm_group_setter_ms={warmGroup.SetterMs:F1} warm_group_idle_ms={warmGroup.IdleMs:F1} warm_group_gap_ms={warmGroup.MaxGapMs:F1} "
                + $"cold_again_ms={coldAgain.VisibleMs:F1} cold_again_setter_ms={coldAgain.SetterMs:F1} "
                + $"rapid_final_visible_ms={rapid.VisibleMs:F1} rapid_final_setter_ms={rapid.SetterMs:F1} rapid_final_gap_ms={rapid.MaxGapMs:F1} "
                + $"rapid_selected={rapid.Selected} rapid_correct={rapid.ContentCorrect}");
            if (window.IsVisible) window.Close();
            await BranchAsync();
        }
        finally
        {
            if (window.IsVisible) window.Close();
            model.Shutdown();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// The same measurement on the branch path: ConversationBranchesViewModel.SetViewed →
    /// ProjectConnection branch reload → timeline/activity rebuild. Uses the real ProjectConnection
    /// and ChatView with a synthetic branch hub.
    /// </summary>
    private static async Task BranchAsync()
    {
        using var hub = new ConversationBranchChecks.BranchHub();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        foreach (var (branch, count) in new[] { (hub.B1, 60), (hub.B2, 55), (hub.B3, 40) })
        {
            hub.Messages[branch] = Enumerable.Range(0, count).Select(index => new MessageView
            {
                MessageId = Guid.NewGuid(), ProjectId = hub.ProjectId, ThreadId = Guid.NewGuid(),
                AuthorPrincipalId = index % 3 == 0 ? "fixed-user" : "", AuthorAgentId = index % 3 == 0 ? null : hub.Agent("小岚"),
                Body = index % 8 == 7
                    ? $"## 分支长消息 {index}\n\n" + string.Join("\n\n", Enumerable.Range(1, 16).Select(n => $"分支固定段落 {n}。"))
                    : $"分支消息 {index}",
                Kind = "text", Mentions = [], CreatedAt = at.AddMinutes(index), BranchId = branch
            }).ToList();
        }
        var group = new GroupViewModel("合成分支切换", "", [Colors.Teal, Colors.SteelBlue], [],
            new ProjectMessageChannel(hub.Gateway, hub.ProjectId)) { ProjectId = hub.ProjectId };
        using var connection = new ProjectConnection(hub.Gateway, group, Dispatcher.CurrentDispatcher, _ => { });
        await connection.StartAsync();
        var branches = group.Branches!;
        await branches.RefreshAsync();
        var chat = new ChatView { DataContext = new ChatFixture(group) };
        var window = new Window
        {
            Content = chat, Width = 1000, Height = 740, ShowActivated = false, ShowInTaskbar = false,
            Title = "Synthetic real branch switch — no user data"
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush.BackdropSolid");
        window.Show();
        try
        {
            var history = (ChatHistoryHost)chat.FindName("MessageHistory")!;
            await UntilAsync(() => !history.IsPreparing, 20000);
            var first = await MeasureBranchAsync(history, branches, group, hub.B2, hub.Messages[hub.B2][^1].Body, "group cold branch B2");
            var warm = await MeasureBranchAsync(history, branches, group, hub.B1, hub.Messages[hub.B1][^1].Body, "group warm branch B1");
            var rowB2 = branches.Branches.Single(item => item.BranchId == hub.B2);
            var watch = Stopwatch.StartNew();
            var gaps = new List<double>();
            var last = Stopwatch.GetTimestamp();
            EventHandler render = (_, _) =>
            {
                var now = Stopwatch.GetTimestamp();
                gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
                last = now;
            };
            CompositionTarget.Rendering += render;
            branches.RequestSwitchCommand.Execute(rowB2);
            await Task.Delay(10);
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B3));
            await Task.Delay(10);
            branches.RequestSwitchCommand.Execute(branches.Branches.Single(item => item.BranchId == hub.B2));
            await UntilAsync(() => branches.ViewedBranchId == hub.B2 && !history.IsPreparing, 20000);
            var rapidMs = watch.Elapsed.TotalMilliseconds;
            await Task.Delay(200);
            CompositionTarget.Rendering -= render;
            var correct = group.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Body == hub.Messages[hub.B2][^1].Body;
            if (!correct) throw new InvalidOperationException("rapid branch switching exposed stale content");
            Console.WriteLine($"real_branch_switch cold_ms={first.VisibleMs:F1} cold_setter_ms={first.SetterMs:F1} cold_gap_ms={first.MaxGapMs:F1} "
                + $"warm_ms={warm.VisibleMs:F1} warm_setter_ms={warm.SetterMs:F1} warm_gap_ms={warm.MaxGapMs:F1} "
                + $"rapid_ms={rapidMs:F1} rapid_gap_ms={gaps.DefaultIfEmpty(0).Max():F1} correct={correct}");
        }
        finally { window.Close(); }
    }

    private static async Task<SwitchSample> MeasureBranchAsync(ChatHistoryHost history, ConversationBranchesViewModel branches, GroupViewModel group, Guid branchId, string expectedBody, string label)
    {
        var row = branches.Branches.Single(item => item.BranchId == branchId);
        var watch = Stopwatch.StartNew();
        var gaps = new List<double>();
        var last = Stopwatch.GetTimestamp();
        EventHandler render = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
            last = now;
        };
        CompositionTarget.Rendering += render;
        double idleMs = -1;
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => idleMs = watch.Elapsed.TotalMilliseconds);
        var setter = Stopwatch.StartNew();
        branches.RequestSwitchCommand.Execute(row);
        setter.Stop();
        await UntilAsync(() => branches.ViewedBranchId == branchId && !history.IsPreparing, 20000);
        var visible = watch.Elapsed.TotalMilliseconds;
        await Task.Delay(200);
        CompositionTarget.Rendering -= render;
        var correct = group.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Body == expectedBody;
        if (!correct) throw new InvalidOperationException(label + ": branch visible content did not match");
        if (setter.Elapsed.TotalMilliseconds > 300 || visible > 1500)
            throw new InvalidOperationException($"{label}: branch switch exceeded the sanity budget (setter={setter.Elapsed.TotalMilliseconds:F1}ms visible={visible:F1}ms)");
        return new SwitchSample(setter.Elapsed.TotalMilliseconds, idleMs, visible, gaps.DefaultIfEmpty(0).Max(), branches.ViewedBranchId == branchId, true);
    }

    private static async Task<SwitchSample> MeasureAsync(MainWindowViewModel model, ChatHistoryHost history, GroupViewModel target, string label)
    {
        var watch = Stopwatch.StartNew();
        var gaps = new List<double>();
        var last = Stopwatch.GetTimestamp();
        EventHandler render = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
            last = now;
        };
        CompositionTarget.Rendering += render;
        double idleMs = -1;
        var idle = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            idleMs = watch.Elapsed.TotalMilliseconds;
        });
        var setter = Stopwatch.StartNew();
        model.OpenConversation(target);
        setter.Stop();
        var visible = await UntilAsync(() => Visible(history, target), 20000);
        var visibleMs = watch.Elapsed.TotalMilliseconds;
        await Task.Delay(250);
        CompositionTarget.Rendering -= render;
        await UntilAsync(() => idleMs >= 0, 2000);
        var correct = await ContentCorrectAsync(history, target);
        if (!correct) throw new InvalidOperationException(label + ": visible content did not match the target conversation");
        if (setter.Elapsed.TotalMilliseconds > 300 || visibleMs > 1500)
            throw new InvalidOperationException($"{label}: real switch exceeded the sanity budget (setter={setter.Elapsed.TotalMilliseconds:F1}ms visible={visibleMs:F1}ms)");
        var sample = new SwitchSample(setter.Elapsed.TotalMilliseconds, idleMs, visibleMs, gaps.DefaultIfEmpty(0).Max(), ReferenceEquals(model.SelectedGroup, target), correct);
        Console.WriteLine($"real_switch_case label=\"{label}\" setter_ms={sample.SetterMs:F1} idle_ms={sample.IdleMs:F1} visible_ms={sample.VisibleMs:F1} max_gap_ms={sample.MaxGapMs:F1} correct={correct}");
        return sample;
    }

    private static async Task<SwitchSample> RapidAsync(MainWindowViewModel model, ChatHistoryHost history, GroupViewModel group, GroupViewModel direct)
    {
        var watch = Stopwatch.StartNew();
        var gaps = new List<double>();
        var last = Stopwatch.GetTimestamp();
        EventHandler render = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
            last = now;
        };
        CompositionTarget.Rendering += render;
        var setter = Stopwatch.StartNew();
        model.OpenConversation(direct);
        setter.Stop();
        await Task.Delay(10);
        model.OpenConversation(group);
        await Task.Delay(10);
        model.OpenConversation(direct);
        await Task.Delay(10);
        model.OpenConversation(group);
        var visible = await UntilAsync(() => Visible(history, group), 20000);
        var visibleMs = watch.Elapsed.TotalMilliseconds;
        await Task.Delay(300);
        CompositionTarget.Rendering -= render;
        var selected = ReferenceEquals(model.SelectedGroup, group);
        var correct = selected && await ContentCorrectAsync(history, group);
        if (!correct) throw new InvalidOperationException("rapid switching exposed stale content or the wrong conversation");
        if (visibleMs > 1500) throw new InvalidOperationException($"rapid real switch exceeded the sanity budget: {visibleMs:F1}ms");
        var sample = new SwitchSample(setter.Elapsed.TotalMilliseconds, 0, visibleMs, gaps.DefaultIfEmpty(0).Max(), selected, correct);
        Console.WriteLine($"real_switch_rapid setter_first_ms={sample.SetterMs:F1} final_visible_ms={visibleMs:F1} max_gap_ms={sample.MaxGapMs:F1} selected_group={selected}");
        return sample;
    }

    private static bool Visible(ChatHistoryHost history, GroupViewModel target) =>
        ReferenceEquals(history.SelectedGroup, target) && !history.IsPreparing && history.ActiveList is { } list
        && ReferenceEquals(list.ItemsSource, target.ChatItems) && list.Items.Count > 0
        && list.ItemContainerGenerator.ContainerFromIndex(list.Items.Count - 1) is FrameworkElement
        && Descendants<ScrollViewer>(list).FirstOrDefault() is { } viewer
        && viewer.ScrollableHeight - viewer.VerticalOffset <= 1;

    private static async Task<bool> ContentCorrectAsync(ChatHistoryHost history, GroupViewModel target)
    {
        if (history.ActiveList is not { } list || !ReferenceEquals(list.ItemsSource, target.ChatItems)) return false;
        if (target.Items.LastOrDefault() is not MessageItemViewModel last) return true;
        try
        {
            await ChatScroll.ScrollToItemAsync(list, last, CancellationToken.None, () => true);
        }
        catch (OperationCanceledException) { return false; }
        await Task.Delay(50);
        var body = Descendants<SelectableMessage>(list).FirstOrDefault(item => ReferenceEquals(item.DataContext, last) && item.Name == "BodyText");
        if (body is null) return false;
        try
        {
            await UntilAsync(() => !RichText.GetIsPreparing(body), 5000);
        }
        catch (TimeoutException) { return false; }
        var text = new TextRange(body.Document.ContentStart, body.Document.ContentEnd).Text;
        return text.Contains(last.Body.Split('\n')[0], StringComparison.Ordinal);
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int timeoutMs)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > until) throw new TimeoutException("real switch condition timed out");
            await Task.Delay(10);
        }
        return true;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed record SwitchSample(double SetterMs, double IdleMs, double VisibleMs, double MaxGapMs, bool Selected, bool ContentCorrect);

    private sealed class Info : IApplicationInfoQuery
    {
        public ApplicationInfo GetApplicationInfo() => new("Code Party", ContractInfo.Version);
    }

    private sealed class SwitchFixture
    {
        private readonly List<ProjectState> projects;

        public SwitchFixture()
        {
            var groupProject = Guid.NewGuid();
            var directProject = Guid.NewGuid();
            projects =
            [
                new ProjectState(groupProject, "合成群聊", ConversationKinds.Group, null),
                new ProjectState(directProject, "合成私聊", ConversationKinds.Direct, Guid.NewGuid())
            ];
            Queries = SearchChecksProxy.Make<IQueryService>((method, args) => method.Name switch
            {
                nameof(IQueryService.GetProjectsAsync) => Task.FromResult(new ProjectsResult
                {
                    Projects = projects.Select(project => project.Project).ToArray()
                }),
                nameof(IQueryService.GetSnapshotAsync) => Task.FromResult(State((Guid)args![0]!).Snapshot()),
                nameof(IQueryService.GetMessagesAsync) => Task.FromResult(State((Guid)args![0]!).Page()),
                nameof(IQueryService.GetBranchMessagesAsync) => Task.FromResult(State((Guid)args![0]!).Page()),
                nameof(IQueryService.GetConversationBranchesAsync) => Task.FromResult(new ConversationBranchesView
                {
                    ProjectId = (Guid)args![0]!, ActiveBranchId = Guid.Empty, BranchRevision = 0, Branches = []
                }),
                _ => throw new NotSupportedException(method.Name)
            });
            Admin = SearchChecksProxy.Make<IAdminService>((method, args) => method.Name switch
            {
                nameof(IAdminService.GetReceiverWorkAsync) => Task.FromResult(new ReceiverWorkListView
                {
                    ProjectId = (Guid)args![0]!, Items = []
                }),
                nameof(IAdminService.GetTeamsAsync) => Task.FromResult(new HarnessHub.Contracts.Admin.TeamsResult { Teams = [] }),
                nameof(IAdminService.GetBranchSessionsAsync) => Task.FromResult(new BranchSessionListView
                {
                    ProjectId = (Guid)args![0]!, Items = [], UnsupportedMembershipIds = []
                }),
                _ => throw new NotSupportedException(method.Name)
            });
            Commands = SearchChecksProxy.Make<ICommandService>((method, _) => throw new NotSupportedException(method.Name));
            Events = SearchChecksProxy.Make<IEventStreamService>((method, args) => method.Name switch
            {
                nameof(IEventStreamService.ReadAsync) => ReadAsync((Guid)args![0]!, (long)args[1]!, (CancellationToken)args[2]!),
                _ => throw new NotSupportedException(method.Name)
            });
        }

        public IQueryService Queries { get; }
        public ICommandService Commands { get; }
        public IAdminService Admin { get; }
        public IEventStreamService Events { get; }

        private async IAsyncEnumerable<ProjectEventView> ReadAsync(Guid projectId, long after,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        private ProjectState State(Guid id) => projects.Single(project => project.Project.ProjectId == id);
    }

    private sealed class ProjectState
    {
        private readonly Guid projectId;
        private readonly string kind;
        private readonly Guid? directAgent;
        private readonly MemberView member;
        private readonly List<MessageView> messages = [];
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-2);

        public ProjectState(Guid projectId, string name, string kind, Guid? directAgent)
        {
            this.projectId = projectId;
            this.kind = kind;
            this.directAgent = directAgent;
            member = new MemberView
            {
                AgentId = directAgent ?? Guid.NewGuid(), MembershipId = Guid.NewGuid(), ParticipationConnectorId = Guid.NewGuid(),
                Name = kind == ConversationKinds.Direct ? "合成私聊好友" : "合成群友", Role = "developer", Responsibilities = "",
                Permissions = PermissionNames.All.ToArray(), Archived = false, Version = 1, ActiveRunCount = 0,
                Receiver = new ReceiverStatusView
                {
                    Status = ReceiverStatuses.Live, Session = ReceiverSessionStates.Ready, Activity = ReceiverActivities.Idle,
                    ReceiverInstanceId = Guid.NewGuid(), ReportedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                    Queue = new ReceiverQueueCounts { Queued = 0, InFlight = 0, WaitingUser = 0, Failed = 0, Unknown = 0 }
                }
            };
            Project = new ProjectView
            {
                ProjectId = projectId, TeamId = Guid.NewGuid(), Name = name, ConversationKind = kind,
                DirectAgentId = directAgent, Version = 1, DispatchPaused = false, CreatedAt = start,
                UserCallName = "Exia", ActiveBranchId = null, BranchRevision = 0
            };
            for (var index = 0; index < 50; index++)
            {
                var body = index % 9 == 8
                    ? $"## 合成长消息 {index}\n\n" + string.Join("\n\n", Enumerable.Range(1, 18).Select(n => $"段落 {n}：固定合成内容，用于测量真实入口的切换与布局。"))
                    : $"合成消息 {index}：固定内容，检查真实入口首屏。";
                messages.Add(new MessageView
                {
                    MessageId = Guid.NewGuid(), ProjectId = projectId, ThreadId = Guid.NewGuid(),
                    AuthorPrincipalId = index % 4 == 0 ? "fixed-user" : "", AuthorAgentId = index % 4 == 0 ? null : member.AgentId,
                    AuthorName = index % 4 == 0 ? "Exia" : member.Name, Body = body, Kind = "text", Mentions = [],
                    CreatedAt = start.AddMinutes(index), BranchId = null
                });
            }
        }

        public ProjectView Project { get; }

        public ProjectSnapshotView Snapshot() => new()
        {
            Project = Project, Members = [member], RecentMessages = [], Tasks = [], ActiveRuns = [],
            Usage = new UsageSummaryView { Scope = UsageScopes.Project, CostByCurrency = [],
                InputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                OutputTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" },
                TotalTokens = new UsageMetricSummary { Quality = "unknown", Completeness = "unknown" } },
            EventCursor = 1, GeneratedAt = DateTimeOffset.UtcNow
        };

        public PageResult<MessageView> Page() => new() { Items = messages.ToArray() };
    }
}
