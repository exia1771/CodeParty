using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>
/// Reads receivers.work (receiver-work.md §5) about every 1.5 s, only while a 全景 page of this conversation is
/// visible and the conversation is in the foreground. The read and the row building run off the Dispatcher;
/// an unchanged set of revisions is not redrawn. Failures stay silent (the panel keeps what it had and backs
/// off); nothing about the content goes into errors.
/// </summary>
public sealed class ReceiverWorkPoller : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1.5);
    private const int MaxBackoffTicks = 8;

    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private bool paused = true;
    private bool busy;
    private int generation;
    private int failures;
    private int skip;

    public ReceiverWorkPoller(ServiceGateway gateway, Guid projectId, GroupViewModel group, Dispatcher dispatcher)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = Interval };
        timer.Tick += (_, _) => _ = PollAsync();
        group.Work.WatchChanged += Update;
    }

    private ConversationWorkViewModel Work => group.Work;

    /// <summary>The branch the conversation shows (conversation-branches §8); rows of another branch are late and dropped.</summary>
    public Func<Guid?>? ShownBranch { get; set; }

    /// <summary>The active branch changed: forget the old branch's rows and read the new branch's at once.</summary>
    public void Restart()
    {
        generation++;
        failures = 0;
        skip = 0;
        Work.Clear();
        if (timer.IsEnabled && !busy) _ = PollAsync();
    }

    /// <summary>Background / suspended / not loaded yet: no reads.</summary>
    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        Update();
    }

    private void Update()
    {
        var run = !paused && Work.IsWatched && !lifetime.IsCancellationRequested;
        if (run == timer.IsEnabled) return;
        if (!run)
        {
            timer.Stop();
            generation++;
            return;
        }

        failures = 0;
        skip = 0;
        timer.Start();
        _ = PollAsync();
    }

    private async Task PollAsync()
    {
        if (busy || paused || !Work.IsWatched || lifetime.IsCancellationRequested) return;
        if (skip > 0) { skip--; return; }
        busy = true;
        var version = generation;
        try
        {
            var token = lifetime.Token;
            var viewed = ShownBranch?.Invoke();
            var list = await ReadAsync(viewed, token);
            var tasks = await ReadTasksAsync(viewed, token);
            if (version != generation || lifetime.IsCancellationRequested || ShownBranch?.Invoke() != viewed) return;
            if (viewed is { } shown && list.Items.Any(item => item.BranchId is { } branch && branch != shown))
                list = list with { Items = list.Items.Where(item => item.BranchId is null || item.BranchId == shown).ToArray() };
            if (viewed is { } shownBranch && tasks is not null && tasks.BranchId != shownBranch) tasks = null;
            failures = 0;
            var signature = WorkBuild.SignatureOf(list, tasks);
            if (signature == Work.Signature) return;

            var owners = group.Members.Where(member => member.AgentId is not null).DistinctBy(member => member.AgentId)
                .ToDictionary(member => member.AgentId!.Value,
                    member => new WorkOwner(member.AgentId!.Value, member.Name, member.Initial, member.StartColor, member.EndColor, member.AvatarImage, true));
            var scope = Work.Scope;
            var previous = Work.Build;
            var previousPlans = Work.Plans;
            var (built, projection) = await Task.Run(() =>
            {
                var now = DateTimeOffset.UtcNow;
                var next = WorkBuild.Create(list, tasks, owners, now);
                return (next, WorkProjection.Create(next, scope, previous, now, previousPlans));
            }, token);
            if (version != generation || lifetime.IsCancellationRequested) return;
            Work.ApplyBuilt(built, projection, scope);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // Older hosts, a transient database error or a removed conversation: keep the last view, retry slower.
            failures = Math.Min(failures + 1, MaxBackoffTicks);
            skip = failures;
        }
        finally
        {
            busy = false;
        }
    }

    /// <summary>
    /// The viewed branch's saved snapshots (receiver-background-tasks §5), so the panel is not empty while browsing an
    /// inactive branch. A host without the branch read falls back to the active-branch read; rows of other branches are
    /// then filtered out by the caller.
    /// </summary>
    private async Task<ReceiverWorkListView> ReadAsync(Guid? viewed, CancellationToken token)
    {
        if (viewed is { } branch && !branchReadUnsupported)
        {
            try
            {
                return await gateway.AdminAsync(admin => admin.GetBranchReceiverWorkAsync(projectId, branch, token));
            }
            catch (Exception exception) when (exception is NotImplementedException or NotSupportedException or MissingMethodException)
            {
                branchReadUnsupported = true;
            }
        }
        return await gateway.AdminAsync(admin => admin.GetReceiverWorkAsync(projectId, token));
    }

    private bool branchReadUnsupported;
    private bool tasksUnsupported;

    /// <summary>
    /// session-tasks.md §6: the viewed branch's current tasks and history (null = active branch). A host without the
    /// read shows no tasks; any other failure propagates so the panel keeps its last view instead of flickering empty.
    /// </summary>
    private async Task<HarnessHub.Contracts.Sessions.SessionTaskListView?> ReadTasksAsync(Guid? viewed, CancellationToken token)
    {
        if (tasksUnsupported) return null;
        try
        {
            return await gateway.AdminAsync(admin => admin.GetSessionTasksAsync(projectId, viewed, token));
        }
        catch (Exception exception) when (exception is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            tasksUnsupported = true;
            return null;
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        generation++;
        timer.Stop();
        group.Work.WatchChanged -= Update;
        group.Work.Clear();
    }
}
