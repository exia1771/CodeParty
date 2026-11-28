using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Reads 后台任务 of the viewed conversation branch (receiver-background-tasks.md §5): about every 3 s while the
/// conversation is shown in the foreground (the header badge), every 1.5 s while a flyout is open. The read and the
/// card building run off the Dispatcher; a result of another branch or an older navigation generation is dropped;
/// an unchanged list is not redrawn. Failures stay silent (the flyout keeps what it had, a calm note, slower retries);
/// nothing about the content goes into errors or logs.
/// </summary>
public sealed class BackgroundTaskPoller : IDisposable
{
    public static readonly TimeSpan ShownInterval = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan OpenInterval = TimeSpan.FromSeconds(1.5);
    private const int MaxBackoffTicks = 8;

    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<BackgroundTaskKey, CancellationToken, Task<BackgroundTaskHistoryView>> historyLoader;
    private bool paused = true;
    private bool busy;
    private bool again;
    private int generation;
    private int failures;
    private int skip;

    public BackgroundTaskPoller(ServiceGateway gateway, Guid projectId, GroupViewModel group, Dispatcher dispatcher)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        this.dispatcher = dispatcher;
        historyLoader = ReadHistoryAsync;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = ShownInterval };
        timer.Tick += (_, _) => _ = PollAsync();
        Tasks.OpenChanged += OnOpenChanged;
        Tasks.ConfigureHistory(gateway.SupportsBackgroundTaskHistory, historyLoader, RunOnUi);
    }

    private void RunOnUi(Action action)
    {
        if (dispatcher.CheckAccess()) action();
        else if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished) _ = dispatcher.InvokeAsync(action);
    }

    private BackgroundTasksViewModel Tasks => group.Background;

    /// <summary>The branch the conversation shows (group: the locally browsed one; direct chat: the active one); null without branches.</summary>
    public Func<Guid?>? ShownBranch { get; set; }

    /// <summary>Title of the shown branch for the flyout header.</summary>
    public Func<string>? BranchTitle { get; set; }

    /// <summary>List reads issued so far (checks).</summary>
    public int Reads { get; private set; }

    /// <summary>Per-helper operation-history reads issued so far (checks).</summary>
    public int HistoryReads { get; private set; }

    /// <summary>The viewed branch changed: forget the old branch's cards and read the new branch's at once.</summary>
    public void Restart()
    {
        generation++;
        failures = 0;
        skip = 0;
        Tasks.Begin(BranchTitle?.Invoke() ?? Loc.T("Background.0001"));
        if (!timer.IsEnabled) return;
        if (busy) again = true;
        else _ = PollAsync();
    }

    /// <summary>Branch titles arrived or changed.</summary>
    public void RefreshTitle() => Tasks.SetTitle(BranchTitle?.Invoke() ?? Loc.T("Background.0001"));

    /// <summary>Background / suspended / not loaded yet: no reads (the badge keeps its last value).</summary>
    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        Update();
    }

    private void OnOpenChanged()
    {
        timer.Interval = Tasks.IsOpen ? OpenInterval : ShownInterval;
        if (!Tasks.IsOpen || !timer.IsEnabled) return;
        // Opening the flyout reads at once (and ignores any backoff), so the list is current.
        skip = 0;
        if (busy) again = true;
        else _ = PollAsync();
    }

    private void Update()
    {
        var run = !paused && !lifetime.IsCancellationRequested;
        if (run == timer.IsEnabled) return;
        if (!run)
        {
            timer.Stop();
            generation++;
            return;
        }

        failures = 0;
        skip = 0;
        timer.Interval = Tasks.IsOpen ? OpenInterval : ShownInterval;
        timer.Start();
        _ = PollAsync();
    }

    private async Task PollAsync()
    {
        if (paused || lifetime.IsCancellationRequested) return;
        if (busy) { again = true; return; }
        if (skip > 0) { skip--; return; }
        busy = true;
        var version = generation;
        try
        {
            var token = lifetime.Token;
            var branch = ShownBranch?.Invoke();
            Reads++;
            var list = await gateway.AdminAsync(admin => admin.GetBackgroundTasksAsync(projectId, branch, token));
            if (version != generation || lifetime.IsCancellationRequested) return;
            // Late result of another branch (a switch raced the read) or another conversation: dropped.
            if (list.ProjectId != projectId || branch is { } shown && list.BranchId != shown || ShownBranch?.Invoke() != branch) return;
            failures = 0;
            Tasks.ConfigureHistory(gateway.SupportsBackgroundTaskHistory, historyLoader, RunOnUi);
            Tasks.SetTitle(BranchTitle?.Invoke() ?? Loc.T("Background.0001"));
            if (Tasks.IsUnchanged(list.Items))
            {
                Tasks.NoteFresh();
                return;
            }

            var owners = new Dictionary<Guid, WorkOwner>();
            foreach (var member in group.Members)
            {
                if (member.MembershipId is not { } membership || owners.ContainsKey(membership)) continue;
                owners[membership] = new WorkOwner(member.AgentId ?? Guid.Empty, member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage, true);
            }
            var items = list.Items.Where(item => item.BranchId == list.BranchId).ToArray();
            var rows = await Task.Run(() =>
            {
                var now = DateTimeOffset.UtcNow;
                return items.Select(item => BackgroundTaskRow.Create(item, owners.GetValueOrDefault(item.MembershipId), now)).ToArray();
            }, token);
            if (version != generation || lifetime.IsCancellationRequested || ShownBranch?.Invoke() != branch) return;
            Tasks.Apply(items, rows);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Older hosts, a transient database error, a deleted branch: keep the last view, retry slower.
            if (version == generation && !lifetime.IsCancellationRequested)
            {
                failures = Math.Min(failures + 1, MaxBackoffTicks);
                skip = failures;
                Tasks.NoteFailure();
            }
        }
        finally
        {
            busy = false;
            if (again && !lifetime.IsCancellationRequested)
            {
                again = false;
                _ = PollAsync();
            }
        }
    }

    private async Task<BackgroundTaskHistoryView> ReadHistoryAsync(BackgroundTaskKey key, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        var version = generation;
        var branch = ShownBranch?.Invoke();
        if (branch is { } shown && key.BranchId != shown)
            throw new OperationCanceledException(linked.Token);
        HistoryReads++;
        var history = await gateway.AdminAsync(admin =>
            admin.GetBackgroundTaskHistoryAsync(projectId, key.BranchId, key.MembershipId, key.SessionKey, key.TaskId, linked.Token));
        if (version != generation || lifetime.IsCancellationRequested || linked.IsCancellationRequested
            || (ShownBranch?.Invoke() is { } after && key.BranchId != after))
        {
            throw new OperationCanceledException();
        }
        return history;
    }

    public void Dispose()
    {
        lifetime.Cancel();
        generation++;
        timer.Stop();
        Tasks.OpenChanged -= OnOpenChanged;
        Tasks.ClearHistoryProvider();
        Tasks.Begin(BranchTitle?.Invoke() ?? Loc.T("Background.0001"));
        Tasks.SetAvailable(false);
    }
}
