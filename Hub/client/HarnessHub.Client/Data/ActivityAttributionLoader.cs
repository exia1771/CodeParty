using System.Collections.Specialized;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.Data;

/// <summary>
/// Event-driven desktop reader for <see cref="HarnessHub.Contracts.IAdminService.GetActivityAttributionsAsync"/>.
/// Consumes Sol's real <see cref="ActivityAttributionQuery"/> / <see cref="ActivityAttributionPage"/> DTOs
/// gated by <see cref="ServiceGateway.SupportsActivityAttributions"/>.
/// <list type="bullet">
/// <item><description>Checks gateway generation before the unsupported flag so switching from an older Hub to a newer one recovers automatically.</description></item>
/// <item><description>Deduplicates and chunks every kind into batches of <see cref="ActivityAttributionQuery.MaxReferencesPerKind"/> (200) to avoid tail starvation.</description></item>
/// <item><description>Drops late responses from another branch, cleared history, or superseded gateway generation.</description></item>
/// <item><description>Re-queries previously unmapped items only when their real observation version advances or on reconnect (no tight polling).</description></item>
/// </list>
/// </summary>
public sealed class ActivityAttributionLoader : IDisposable
{
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(120);
    private static readonly Regex ValidActionPattern = new("^e[0-9a-f]{32}$", RegexOptions.CultureInvariant);

    private readonly ServiceGateway gateway;
    private readonly Guid projectId;
    private readonly GroupViewModel group;
    private readonly DispatcherTimer coalesceTimer;
    private readonly CancellationTokenSource lifetime = new();

    private readonly HashSet<(Guid MembershipId, string ActionId)> attemptedTurns = [];
    private readonly HashSet<Guid> attemptedMessages = [];
    private readonly HashSet<Guid> releasedMessages = [];
    private readonly Dictionary<string, long> attemptedActivities = new(StringComparer.Ordinal);
    private readonly Dictionary<(Guid MembershipId, string SessionKey, string TaskId), DateTimeOffset> attemptedBackground = [];
    private readonly HashSet<ThreadViewModel> observedThreads = new(ReferenceEqualityComparer.Instance);

    private long lastGatewayGeneration;
    private bool endpointUnsupported;
    private Guid? trackedBranchId;
    private int generation;
    private bool paused = true;
    private bool busy;
    private bool again;
    private bool disposed;

    public ActivityAttributionLoader(ServiceGateway gateway, Guid projectId, GroupViewModel group, Dispatcher dispatcher)
    {
        this.gateway = gateway;
        this.projectId = projectId;
        this.group = group;
        lastGatewayGeneration = gateway.Generation;
        group.AwaitingMessageAttribution = AwaitingFirstRead;

        coalesceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = CoalesceDelay };
        coalesceTimer.Tick += (_, _) =>
        {
            coalesceTimer.Stop();
            _ = RefreshAsync();
        };

        group.TimelineItems.CollectionChanged += OnCollectionChanged;
        group.Items.CollectionChanged += OnCollectionChanged;
        group.Background.Visible.CollectionChanged += OnCollectionChanged;
        group.Activity.AllRows.CollectionChanged += OnCollectionChanged;
    }

    // Initial history is populated while polling is still paused. Hold only
    // unknown messages, and never hide a released standalone message on resync.
    private bool AwaitingFirstRead(Guid id) =>
        id != Guid.Empty && !releasedMessages.Contains(id) && !endpointUnsupported
        && gateway.SupportsActivityAttributions && ShownBranch?.Invoke() is { } branch && branch != Guid.Empty
        && !group.DefaultTurnAnchorResolver.TryGetMessage(branch, id, out _);

    /// <summary>The currently viewed branch; null when the Hub has no branch scope.</summary>
    public Func<Guid?>? ShownBranch { get; set; }

    /// <summary>Optional timeline activities source whose loaded ActivityIds can also be attributed.</summary>
    public Func<IReadOnlyList<TimelineActivityView>>? TimelineActivitiesProvider { get; set; }

    /// <summary>Number of RPC batch requests sent (diagnostics &amp; checks).</summary>
    public int Reads { get; private set; }

    /// <summary>Raised after a batch adds new confirmed attributions so snapshot readers can fetch matching turn details.</summary>
    public event Action? AttributionsApplied;

    public bool IsSupported
    {
        get
        {
            SyncGatewayGeneration();
            return gateway.SupportsActivityAttributions && !endpointUnsupported;
        }
    }

    /// <summary>Validates <c>action_id</c> against Hub's <c>e + 32 lower hex</c> rule before batching.</summary>
    public static bool IsValidActionId(string? actionId) =>
        !string.IsNullOrEmpty(actionId) && ValidActionPattern.IsMatch(actionId);

    public void SetPaused(bool value)
    {
        if (paused == value) return;
        paused = value;
        if (paused)
        {
            coalesceTimer.Stop();
            generation++;
            return;
        }
        RequestRefresh();
    }

    /// <summary>Branch switch: drop in-flight reads for the old branch and schedule attribution for the new branch.</summary>
    public void Restart()
    {
        generation++;
        coalesceTimer.Stop();
        ClearAttempted();
        trackedBranchId = ShownBranch?.Invoke();
        if (!paused && !disposed) RequestRefresh();
    }

    /// <summary>Branch history cleared: discard pre-clear cached attributions for that branch and drop in-flight reads.</summary>
    public void ResetForHistoryClear(Guid branchId)
    {
        generation++;
        coalesceTimer.Stop();
        ClearAttempted();
        group.DefaultTurnAnchorResolver.ClearBranch(branchId);
        group.RefreshChatStream();
        if (!paused && !disposed) RequestRefresh();
    }

    /// <summary>Reconnect / resync: keep confirmed attributions unless gateway generation changed, and allow one re-query of previously unknown refs.</summary>
    public void OnReconnect()
    {
        SyncGatewayGeneration();
        ClearAttempted(reconnect: true);
        if (!paused && !disposed) RequestRefresh();
    }

    /// <summary>Schedules a coalesced attribution batch for any unqueried loaded references.</summary>
    public void RequestRefresh()
    {
        if (disposed || paused || lifetime.IsCancellationRequested) return;
        if (busy)
        {
            again = true;
            return;
        }
        if (!coalesceTimer.IsEnabled) coalesceTimer.Start();
    }

    /// <summary>Immediately executes pending attribution reads (deterministic entry for checks and explicit resync).</summary>
    public Task FlushAsync(CancellationToken cancellationToken = default)
    {
        coalesceTimer.Stop();
        return RefreshAsync(cancellationToken);
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        SyncObservedThreads();
        RequestRefresh();
    }

    private void SyncObservedThreads()
    {
        var current = new HashSet<ThreadViewModel>(DefaultFriendTurnAnchorResolver.EnumerateThreads(group), ReferenceEqualityComparer.Instance);
        foreach (var stale in observedThreads.Where(thread => !current.Contains(thread)).ToArray())
        {
            stale.Replies.CollectionChanged -= OnThreadRepliesChanged;
            observedThreads.Remove(stale);
        }
        foreach (var thread in current)
        {
            if (observedThreads.Add(thread))
                thread.Replies.CollectionChanged += OnThreadRepliesChanged;
        }
    }

    private void OnThreadRepliesChanged(object? sender, NotifyCollectionChangedEventArgs args) => RequestRefresh();

    private void SyncGatewayGeneration()
    {
        var currentGen = gateway.Generation;
        if (currentGen == lastGatewayGeneration) return;
        lastGatewayGeneration = currentGen;
        endpointUnsupported = false;
        generation++;
        ClearAttempted();
        group.DefaultTurnAnchorResolver.ClearAll();
    }

    private void ClearAttempted(bool reconnect = false)
    {
        if (!reconnect) releasedMessages.Clear();
        attemptedTurns.Clear();
        attemptedMessages.Clear();
        attemptedActivities.Clear();
        attemptedBackground.Clear();
    }

    private async Task RefreshAsync(CancellationToken externalToken = default)
    {
        if (disposed || paused || lifetime.IsCancellationRequested || externalToken.IsCancellationRequested) return;
        if (busy)
        {
            again = true;
            return;
        }

        // Check gateway generation BEFORE checking endpointUnsupported so switching from an older Hub
        // to a newer Hub that supports activity_attributions recovers cleanly.
        SyncGatewayGeneration();
        if (!gateway.SupportsActivityAttributions || endpointUnsupported) return;

        var branch = ShownBranch?.Invoke();
        if (branch is not { } branchId || branchId == Guid.Empty) return;

        if (trackedBranchId != branchId)
        {
            trackedBranchId = branchId;
            ClearAttempted();
        }

        SyncObservedThreads();

        busy = true;
        var capturedGeneration = generation;
        var capturedGatewayGen = gateway.Generation;
        var anyApplied = false;
        List<Guid> requestedMessages = [];

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, externalToken);
            var token = linked.Token;

            var (turns, messageIds, activities, backgroundTasks) = GatherPendingReferences(branchId);
            requestedMessages = messageIds;
            if (turns.Count == 0 && messageIds.Count == 0 && activities.Count == 0 && backgroundTasks.Count == 0)
                return;

            var max = ActivityAttributionQuery.MaxReferencesPerKind;
            var turnOffset = 0;
            var msgOffset = 0;
            var actOffset = 0;
            var bgOffset = 0;

            while (turnOffset < turns.Count || msgOffset < messageIds.Count || actOffset < activities.Count || bgOffset < backgroundTasks.Count)
            {
                if (disposed || paused || capturedGeneration != generation || capturedGatewayGen != gateway.Generation
                    || ShownBranch?.Invoke() != branchId || token.IsCancellationRequested)
                {
                    return;
                }

                var turnBatch = Slice(turns, ref turnOffset, max);
                var msgBatch = Slice(messageIds, ref msgOffset, max);
                var actBatch = Slice(activities, ref actOffset, max);
                var bgBatch = Slice(backgroundTasks, ref bgOffset, max);

                var query = new ActivityAttributionQuery
                {
                    Turns = turnBatch,
                    MessageIds = msgBatch,
                    ActivityIds = actBatch.Select(item => item.ActivityId).ToArray(),
                    BackgroundTasks = bgBatch.Select(item => item.Ref).ToArray()
                };

                Reads++;
                var page = await gateway.AdminAsync(capturedGatewayGen, token,
                    admin => admin.GetActivityAttributionsAsync(projectId, branchId, query, token));

                if (disposed || paused || capturedGeneration != generation || capturedGatewayGen != gateway.Generation
                    || ShownBranch?.Invoke() != branchId || token.IsCancellationRequested)
                {
                    return;
                }

                if (page.ProjectId != projectId || page.BranchId != branchId)
                    return;

                if (group.DefaultTurnAnchorResolver.ApplyPage(page))
                    anyApplied = true;

                foreach (var t in turnBatch) attemptedTurns.Add((t.MembershipId, t.ActionId));
                foreach (var id in msgBatch) attemptedMessages.Add(id);
                foreach (var act in actBatch) attemptedActivities[act.ActivityId] = act.Sequence;
                foreach (var bg in bgBatch) attemptedBackground[(bg.Ref.MembershipId, bg.Ref.SessionKey, bg.Ref.TaskId)] = bg.UpdatedAt;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
        }
        catch (Exception exception) when (exception is NotImplementedException or NotSupportedException or MissingMethodException)
        {
            if (capturedGatewayGen == gateway.Generation)
                endpointUnsupported = true;
        }
        catch (Exception)
        {
            // Transient failures leave already-confirmed attributions intact; unattempted items remain eligible on retry/reconnect.
        }
        finally
        {
            busy = false;
            // An empty result or failure must also release public messages.
            // Keep failed reads eligible for the normal reconnect/retry path.
            if (!disposed && capturedGeneration == generation && capturedGatewayGen == gateway.Generation
                && ShownBranch?.Invoke() == branchId)
            {
                releasedMessages.UnionWith(requestedMessages);
                if (anyApplied || requestedMessages.Count > 0) group.RefreshChatStream();
                if (anyApplied) AttributionsApplied?.Invoke();
            }
            if (again && !disposed && !paused && !lifetime.IsCancellationRequested)
            {
                again = false;
                RequestRefresh();
            }
        }
    }

    private (
        List<ActivityTurnRef> Turns,
        List<Guid> MessageIds,
        List<(string ActivityId, long Sequence)> Activities,
        List<(ActivityBackgroundRef Ref, DateTimeOffset UpdatedAt)> BackgroundTasks)
        GatherPendingReferences(Guid branchId)
    {
        var resolver = group.DefaultTurnAnchorResolver;

        var turnSet = new HashSet<(Guid MembershipId, string ActionId)>();
        var turns = new List<ActivityTurnRef>();
        void TryAddTurn(Guid? membershipId, string? rawActionId)
        {
            if (membershipId is not { } mem || mem == Guid.Empty) return;
            var action = rawActionId?.Trim();
            if (!IsValidActionId(action)) return;
            if (resolver.TryGetTurn(branchId, mem, action!, out _)) return;
            if (attemptedTurns.Contains((mem, action!))) return;
            if (turnSet.Add((mem, action!)))
                turns.Add(new ActivityTurnRef(mem, action!));
        }

        foreach (var member in group.Members)
        {
            TryAddTurn(member.MembershipId, member.Receiver.ActiveTurn?.ActionId);
            TryAddTurn(member.MembershipId, member.Receiver.LastOutcome?.ActionId);
        }
        if (group.IsDirect && group.DirectFriend is { } direct)
        {
            TryAddTurn(direct.MembershipId, direct.Receiver.ActiveTurn?.ActionId);
            TryAddTurn(direct.MembershipId, direct.Receiver.LastOutcome?.ActionId);
        }
        if (group.TurnControls is { } controls)
        {
            foreach (var target in controls.Targets)
                TryAddTurn(target.View.MembershipId, target.View.ActiveTurn.ActionId);
        }

        var msgSet = new HashSet<Guid>();
        var messageIds = new List<Guid>();
        void TryAddMessage(Guid? id)
        {
            if (id is not { } msgId || msgId == Guid.Empty) return;
            if (resolver.TryGetMessage(branchId, msgId, out _)) return;
            if (attemptedMessages.Contains(msgId)) return;
            if (msgSet.Add(msgId))
                messageIds.Add(msgId);
        }

        foreach (var item in group.Items)
        {
            switch (item)
            {
                case MessageItemViewModel { IsMine: false, MessageId: { } id }:
                    TryAddMessage(id);
                    break;
                case InteractionCardViewModel card:
                    TryAddMessage(card.MessageId);
                    break;
            }
        }
        foreach (var thread in group.InlineThreads)
        {
            foreach (var reply in thread.Replies.OfType<MessageItemViewModel>())
            {
                if (!reply.IsMine) TryAddMessage(reply.MessageId);
            }
        }

        var activities = new List<(string ActivityId, long Sequence)>();
        if (TimelineActivitiesProvider?.Invoke() is { Count: > 0 } loadedActivities)
        {
            var actSet = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in loadedActivities)
            {
                if (item.BranchId != branchId) continue;
                if (string.IsNullOrEmpty(item.ActivityId) || item.ActivityId.Length > 64) continue;
                if (resolver.TryGetActivity(branchId, item.ActivityId, out _)) continue;
                if (attemptedActivities.TryGetValue(item.ActivityId, out var seenSeq) && item.Sequence <= seenSeq) continue;
                if (actSet.Add(item.ActivityId))
                    activities.Add((item.ActivityId, item.Sequence));
            }
        }

        var bgSet = new HashSet<(Guid MembershipId, string SessionKey, string TaskId)>();
        var backgroundTasks = new List<(ActivityBackgroundRef Ref, DateTimeOffset UpdatedAt)>();
        foreach (var task in group.Background.Items)
        {
            var source = task.Row.Source;
            if (source.BranchId != branchId) continue;
            var mem = source.MembershipId;
            var sessionKey = source.SessionKey;
            var taskId = source.Task.Id;
            if (mem == Guid.Empty
                || string.IsNullOrEmpty(sessionKey) || sessionKey.Length > ReceiverWorkLimits.MaxSessionKeyLength
                || string.IsNullOrEmpty(taskId) || taskId.Length > ReceiverBackgroundTaskLimits.MaxIdLength)
            {
                continue;
            }
            if (resolver.TryGetBackgroundTask(branchId, mem, sessionKey, taskId, out _)) continue;
            var updatedAt = source.Task.UpdatedAt;
            if (attemptedBackground.TryGetValue((mem, sessionKey, taskId), out var seenAt) && updatedAt <= seenAt) continue;
            if (bgSet.Add((mem, sessionKey, taskId)))
                backgroundTasks.Add((new ActivityBackgroundRef(mem, sessionKey, taskId), updatedAt));
        }

        return (turns, messageIds, activities, backgroundTasks);
    }

    private static List<T> Slice<T>(List<T> source, ref int offset, int max)
    {
        if (offset >= source.Count) return [];
        var count = Math.Min(max, source.Count - offset);
        var slice = source.GetRange(offset, count);
        offset += count;
        return slice;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (group.AwaitingMessageAttribution == AwaitingFirstRead)
        {
            group.AwaitingMessageAttribution = null;
            group.RefreshChatStream();
        }
        lifetime.Cancel();
        generation++;
        coalesceTimer.Stop();
        group.TimelineItems.CollectionChanged -= OnCollectionChanged;
        group.Items.CollectionChanged -= OnCollectionChanged;
        group.Background.Visible.CollectionChanged -= OnCollectionChanged;
        group.Activity.AllRows.CollectionChanged -= OnCollectionChanged;
        foreach (var thread in observedThreads)
            thread.Replies.CollectionChanged -= OnThreadRepliesChanged;
        observedThreads.Clear();
        ClearAttempted();
    }
}
