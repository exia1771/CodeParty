using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Client.ViewModels.Overview;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Interactions;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Remote;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>Sends the user's messages through the command service with stable idempotency ids.</summary>
public sealed class ProjectMessageChannel(ServiceGateway gateway, Guid projectId, Func<Guid?>? shownBranch = null) : IMessageChannel
{
    // First messages also need the committed branch from the receipt.
    internal Task<CommandResult<SendMessageResult>?> SendCommandAsync(MessageItemViewModel message,
        StartSideQuestionInput? sideQuestion = null, bool startNewBranch = false)
    {
        // Retries reuse both ids, so a send that actually landed is replayed, never duplicated.
        var clientId = message.ClientMessageId.ToString("N");
        // branch-sessions.md §4.1: the branch the user saw is the target; captured once so a retry sends the same request.
        var starting = startNewBranch || sideQuestion is not null;
        if (!starting) message.ExpectedBranchId ??= shownBranch?.Invoke();
        var contextBranches = message.ContextBranchIds;
        var extensionMentions = message.ExtensionReferences;
        var outgoing = message.Outgoing;
        var command = new SendMessageCommand
        {
            Body = message.Body,
            ClientMessageId = clientId,
            Mentions = message.MentionIds.Count > 0 ? message.MentionIds : null,
            // A reply to a reply names that reply; the service files it under the thread root.
            ParentMessageId = message.ReplyToMessageId ?? message.ParentMessageId,
            ContextBranchIds = contextBranches.Count > 0 ? contextBranches : null,
            ExtensionMentions = extensionMentions.Count > 0 ? extensionMentions.Select(e => e.ToInput()).ToArray() : null,
            SideQuestion = sideQuestion,
            StartNewBranch = startNewBranch ? true : null,
            NewBranchModels = startNewBranch ? message.NewBranchModels : null,
            SteerActiveTurn = !starting && outgoing.Count == 0 && contextBranches.Count == 0
                && extensionMentions.Count == 0 && !string.IsNullOrWhiteSpace(message.Body) ? true : null,
            BranchId = starting ? null : message.ExpectedBranchId
        };
        var options = new CommandOptions { IdempotencyKey = $"msg-{clientId}" };
        return gateway.MessageSendAsync<CommandResult<SendMessageResult>?>(async (commands, remote, meta) =>
        {
            // An older Hub could ignore start_new_branch and route to the current conversation.
            if (startNewBranch && !(meta?.Entries.NewBranchStart ?? gateway.SupportsNewBranchStart))
                throw new ComposerAttachmentException(Loc.T("Branch.Draft.UpdateHub"));
            if (command.NewBranchModels is not null && !(meta?.Entries.NewBranchModels ?? gateway.SupportsNewBranchModels))
                throw new ComposerAttachmentException(Loc.T("Branch.Draft.UpdateHub"));
            var supportsLocalMentions = meta is null
                ? gateway.SupportsLocalExtensionMentions
                : meta.Entries is { MessageExtensionMentions: true, ReceiverExtensions: true, ReceiverSharedMcp: false };
            if (extensionMentions.Any(e => !e.IsBuiltin) && !supportsLocalMentions)
                throw new ComposerAttachmentException(Loc.T("Conn.0008"));
            if (extensionMentions.Any(e => e.IsBuiltin) && !(meta?.Entries.BuiltinExtensionMentions ?? gateway.SupportsBuiltinExtensionMentions))
                throw new ComposerAttachmentException(Loc.T("Conn.0106"));
            if (outgoing.Count > 0)
                message.UseAttachmentStaging ??= remote is not null && meta?.Entries.AttachmentStaging == true;
            if (message.UseAttachmentStaging == true)
            {
                if (remote is null || meta?.Entries.AttachmentStaging == false)
                    throw new ComposerAttachmentException(Loc.T("Conn.0009"));
                return await StagedAttachmentUploader.SendAsync(remote, meta?.Limits, projectId,
                    command with { ExpectedBranchId = command.BranchId }, options, message);
            }

            // Older hubs still accept inline data. A body that exceeds the limit even before JSON encoding
            // is refused before loading any bytes. Encode only one local snapshot at a time.
            var requestLimit = meta?.Limits.CommandBodyBytes is > 0 and var limit ? limit : 64 * 1024 * 1024;
            if (outgoing.Sum(file => ((file.ByteSize + 2) / 3) * 4) >= requestLimit)
                throw new ComposerAttachmentException(Loc.T("Conn.0010"));
            return await Task.Run(() => commands.SendMessageAsync(projectId, command with
            {
                Attachments = outgoing.Count == 0 ? null : outgoing.Select(file => new MessageAttachmentInput
                {
                    Kind = file.IsImage ? "image" : "file",
                    Name = file.Name,
                    MediaType = file.MediaType,
                    DataBase64 = file.EncodeInline()
                }).ToArray()
            }, options));
        });
    }

    public async Task<SendOutcome> SendAsync(MessageItemViewModel message)
    {
        var extensionMentions = message.ExtensionReferences;
        try
        {
            var result = await SendCommandAsync(message);
            return result is null
                ? new SendOutcome(SendState.Failed, Error: Loc.T("Conn.0011"), RestoreDraft: true)
                : new SendOutcome(SendState.Received, result.Data.MessageId, ServerCreatedAt: result.Data.CreatedAt);
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.BranchConflict)
        {
            return new SendOutcome(SendState.Failed, Error: Loc.T("Conn.0012"), BranchConflict: true);
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.VersionConflict && extensionMentions.Count > 0)
        {
            return new SendOutcome(SendState.Failed, Error: Loc.T("Conn.0013"), RestoreDraft: true);
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.ParticipationConflict
            && TryReadWorkspaceSelectionDetails(exception, out var recoveryMembershipId, out var recoveryBranchId))
        {
            return new SendOutcome(SendState.Failed,
                Error: UiError.From(exception).Message,
                WorkspaceRecoveryMembershipId: recoveryMembershipId,
                WorkspaceRecoveryBranchId: recoveryBranchId);
        }
        catch (DesktopTransportException exception)
        {
            return new SendOutcome(SendState.Failed,
                Error: Loc.T("Conn.0014") + UiError.From(exception).Message + Loc.T("Conn.0015"));
        }
        catch (HarnessHubBusinessException exception) when (message.IsFirstSideQuestion
            && exception.Code is BusinessErrorCodes.ResourceBusy or BusinessErrorCodes.ValidationError
                or BusinessErrorCodes.NotFound or BusinessErrorCodes.Forbidden)
        {
            // A rejected first question can be edited and addressed again. A lost
            // transport acknowledgement above must keep the original request intact.
            return new SendOutcome(SendState.Failed, Error: UiError.From(exception).Message, RestoreDraft: true);
        }
        catch (ComposerAttachmentException exception)
        {
            return new SendOutcome(SendState.Failed, Error: exception.Message,
                RestoreDraft: extensionMentions.Count > 0 || message.IsFirstSideQuestion && !message.AttachmentCommitUnconfirmed);
        }
        catch (Exception exception)
        {
            return new SendOutcome(SendState.Failed, Error: UiError.From(exception).Message);
        }
    }

    private static bool TryReadWorkspaceSelectionDetails(
        HarnessHubBusinessException exception,
        out Guid membershipId,
        out Guid? branchId)
    {
        membershipId = Guid.Empty;
        branchId = null;
        if (exception.Details is null) return false;
        var reason = TryReadStringDetail(exception.Details, "reason");
        if (reason is not ("workspace_selection_required" or "workspace_required")) return false;
        if (!TryReadGuidDetail(exception.Details, "membership_id", out membershipId)) return false;
        branchId = TryReadGuidDetail(exception.Details, "branch_id", out var parsedBranchId) ? parsedBranchId : null;
        return true;
    }

    private static string? TryReadStringDetail(IReadOnlyDictionary<string, object?> details, string key) =>
        details.GetValueOrDefault(key) switch
        {
            string text => text,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => null
        };

    private static bool TryReadGuidDetail(IReadOnlyDictionary<string, object?> details, string key, out Guid value)
    {
        switch (details.GetValueOrDefault(key))
        {
            case Guid guid when guid != Guid.Empty:
                value = guid;
                return true;
            case string text when Guid.TryParse(text, out var parsed) && parsed != Guid.Empty:
                value = parsed;
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } element when element.TryGetGuid(out var parsed) && parsed != Guid.Empty:
                value = parsed;
                return true;
            default:
                value = Guid.Empty;
                return false;
        }
    }
}

/// <summary>
/// Keeps one open group in sync with the service. The first screen comes from a consistent snapshot
/// plus the latest message page; afterwards the replayable event stream says what changed and the
/// affected data is re-queried (events carry references, not bodies). Runtime freshness also ages
/// without any event, so active runs are re-read on a timer. Disposing cancels everything, and late
/// results are dropped so a switched-away group is never written to.
/// </summary>
public sealed partial class ProjectConnection : IDisposable
{
    private static readonly TimeSpan CoalesceWindow = TimeSpan.FromMilliseconds(12);
    private const int MaxFastBatchIds = 32;
    private static readonly TimeSpan RuntimeThrottle = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FreshnessInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ConnectionInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(3);
    private const int MaxGapPages = 5;

    private readonly ServiceGateway gateway;
    private readonly ReceiverTurnControlsViewModel turnControls;
    private readonly ReceiverWorkPoller workPoller;
    private readonly BackgroundTaskPoller backgroundPoller;
    private readonly ReceiverEventFailurePoller failurePoller;
    private readonly TimelineActivitiesViewModel timelineActivities;
    private readonly ActivityAttributionLoader attributionLoader;
    private readonly ChatActivitySnapshotLoader snapshotLoader;
    private readonly GroupViewModel group;
    private readonly Guid projectId;
    private readonly Dispatcher dispatcher;
    private readonly Action<UiError?> reportStatus;
    private readonly AvatarStore? avatars;
    private readonly AttachmentFiles? attachments;
    private readonly Action<GroupViewModel, ProjectEventView, long>? incomingMention;
    private readonly long? attentionReplayAfter;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource branchActivationCts;
    private readonly object historyLoadOwner = new();
    private CancellationTokenSource? eventLifetime;
    private Task eventPump = Task.CompletedTask;
    private bool suspended;
    private int activationVersion;
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private bool refreshing;
    private RefreshBatch? pendingRefresh;
    private int refreshVisibilityVersion;

    private sealed class RefreshBatch(int version, int visibilityVersion)
    {
        public int Version { get; } = version;
        public int VisibilityVersion { get; } = visibilityVersion;
        public bool Messages { get; set; }
        public bool Runtime { get; set; }
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private readonly SemaphoreSlim historyGate = new(1, 1);
    private readonly ConcurrentQueue<(ProjectEventView Event, long Generation)> pendingEvents = new();
    private readonly Dictionary<Guid, MemberViewModel> members = [];
    private readonly Dictionary<Guid, Dictionary<string, MemberViewModel>> historicalAuthors = [];
    private readonly Dictionary<Guid, InteractionCardViewModel> interactionCards = [];
    private readonly Dictionary<Guid, long> interactionReads = [];
    private long interactionReadSerial;
    private readonly DispatcherTimer runtimeTimer;
    private readonly DispatcherTimer freshnessTimer;
    private readonly DispatcherTimer recoveryTimer;
    private bool runtimeRefreshPending;
    private HistoryEdgeViewModel? edge;
    private string? olderCursor;
    private int drainScheduled;
    private int drainRunning;
    private int drainDirty;
    private readonly List<Guid> pendingFastRootIds = [];
    private readonly Dictionary<Guid, long> fastRootSeqs = [];
    private readonly Dictionary<Guid, Guid> pendingFastReplyThreads = [];
    private readonly HashSet<Guid> pendingFastIdSet = [];
    private bool fastFetchRunning;
    private bool fastFetchDirty;
    private bool pointFetchSupported = true;
    private long? batchLookupUnavailableGeneration;
    private long eventCursor;
    private long runtimeEventCursor;
    private long unreadReplayThrough;
    private long? unreadReplayAfter;
    private long? legacyRootGapCheckAfter;
    private DateTimeOffset? timelineOldestCreatedAt;
    private bool timelineHasOlderCursor;
    private bool timelineHasExactCursor;
    // Per-branch message page cursors avoid advancing global SSE or another branch's unread watermark from a single-branch page read.
    private readonly Dictionary<Guid, long> branchPageCursors = [];
    private readonly HashSet<Guid> contiguousRootIds = [];
    private long shownRootSeq;
    private bool rootGapOpen;
    private Guid? timelineRebuildBranchKey;
    private readonly List<(ProjectEventView Event, long Generation)> stagedRebuildEvents = [];
    // Consuming an event is not the same as applying its queried message to the timeline; keep sets per-branch so
    // background-branch traffic never pins the shown branch cursor or triggers cross-branch page queries.
    private readonly Dictionary<Guid, Dictionary<long, Guid>> unappliedByBranch = [];
    private static Guid BranchBucketKey(Guid? branchId) => branchId ?? Guid.Empty;
    private Dictionary<long, Guid> UnappliedFor(Guid? branchId)
    {
        var key = BranchBucketKey(branchId);
        if (!unappliedByBranch.TryGetValue(key, out var bucket))
            unappliedByBranch[key] = bucket = [];
        return bucket;
    }
    private bool loaded;
    private bool inBackground;
    private bool resourcesDirty;
    private IReadOnlyList<TaskSummaryView> latestTasks = [];
    private readonly Dictionary<Guid, ReplyTally> replyTallies = [];
    private readonly Dictionary<Guid, UsageSummaryView> runTotals = [];
    private ProjectSnapshotView? lastSnapshot;
    private DateTimeOffset lastRuntimeRead;
    private bool totalsRunning;
    private bool totalsAgain;
    private IReadOnlyList<Guid> totalRunIds = [];
    private bool threadRefreshRunning;
    private readonly HashSet<ThreadViewModel> pendingThreadRefresh = [];
    private IReadOnlyList<MessageItemViewModel> timelineBuildSends = [];

    private void ReleaseTimelineBuildSends()
    {
        var captured = timelineBuildSends;
        timelineBuildSends = [];
        foreach (var message in captured)
        {
            message.IsTimelineBuildAttached = false;
            if (message.MessageId is null && message.IsFailed && !group.Items.Contains(message)) group.RestoreDetachedSend(message);
        }
    }

    /// <summary>What is known about one thread's replies: the exact total once read in full, else what arrived this session.</summary>
    private sealed class ReplyTally
    {
        public HashSet<Guid> Seen { get; } = [];

        public int? Total { get; set; }

        public int Fresh { get; set; }

        public bool BaselineNeedsVerify { get; set; }
    }

    public ProjectConnection(ServiceGateway gateway, GroupViewModel group, Dispatcher dispatcher, Action<UiError?> reportStatus, AvatarStore? avatars = null, AttachmentFiles? attachments = null,
        Action<GroupViewModel, ProjectEventView, long>? incomingMention = null, long? attentionReplayAfter = null)
    {
        branchActivationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        this.gateway = gateway;
        this.avatars = avatars;
        this.attachments = attachments;
        this.incomingMention = incomingMention;
        this.attentionReplayAfter = attentionReplayAfter;
        this.group = group;
        group.FlatMessageTimeline = gateway.SupportsFlatMessageTimeline;
        projectId = group.ProjectId ?? throw new ArgumentException("Only service-backed groups can connect.", nameof(group));
        turnControls = new ReceiverTurnControlsViewModel(gateway, projectId) { Refresh = RefreshTurnControlsAsync };
        group.SetTurnControls(turnControls);
        group.SetWorkspaceSessions(new ConversationWorkspaceViewModel(gateway, projectId));
        this.dispatcher = dispatcher;
        group.Work.Clear();
        workPoller = new ReceiverWorkPoller(gateway, projectId, group, dispatcher);
        backgroundPoller = new BackgroundTaskPoller(gateway, projectId, group, dispatcher);
        failurePoller = new ReceiverEventFailurePoller(gateway, projectId, group, dispatcher);
        timelineActivities = new TimelineActivitiesViewModel(gateway, projectId, () => ShownBranchId);
        attributionLoader = new ActivityAttributionLoader(gateway, projectId, group, dispatcher)
        {
            TimelineActivitiesProvider = () => timelineActivities.Items.Select(row => row.View).ToArray()
        };
        snapshotLoader = new ChatActivitySnapshotLoader(gateway, projectId, group, dispatcher);
        snapshotLoader.HistoryStateChanged += OnSnapshotHistoryStateChanged;
        timelineActivities.Changed += OnTimelineActivitiesChanged;
        attributionLoader.AttributionsApplied += OnAttributionsApplied;
        group.SetTimelineActivities(timelineActivities);
        InitializeBranches();
        group.RemoveMemberHandler = RemoveMemberAsync;
        group.Background.SetAvailable(true);
        this.reportStatus = reportStatus;

        // Show the first receiver update immediately and merge subsequent updates into one trailing read.
        runtimeTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = RuntimeThrottle };
        runtimeTimer.Tick += (_, _) =>
        {
            runtimeTimer.Stop();
            if (!runtimeRefreshPending) return;
            runtimeRefreshPending = false;
            runtimeTimer.Start();
            _ = RefreshGatedAsync(messages: false, runtime: true);
        };
        recoveryTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = RetryDelay };
        recoveryTimer.Tick += (_, _) =>
        {
            recoveryTimer.Stop();
            _ = ResyncAsync();
        };

        // Freshness (current → stale → unavailable) changes with time alone and emits no event.
        freshnessTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = FreshnessInterval };
        freshnessTimer.Tick += (_, _) =>
        {
            // A receiver report past its lease expiry is re-read before it is shown as lost: renewals
            // emit no event, so the service may already hold a later expiry (acp-participation §6).
            var now = DateTimeOffset.UtcNow;
            // A connector's last request also emits no event; re-read members now and then so the avatar dot
            // follows it (the service records it at most once a minute), and age "recently seen" meanwhile.
            if (members.Values.Any(member =>
                    member.HasRuns || member.IsBusy ||
                    (member.Receiver.IsLive && member.Receiver.ExpiresAt is { } expiresAt && expiresAt <= now)) ||
                (members.Count > 0 && now - lastRuntimeRead >= ConnectionInterval))
            {
                RequestRuntimeRefresh();
            }

            foreach (var member in members.Values)
            {
                member.RefreshConnection();
            }
            if (branches.SessionReadError is not null)
                branches.NoteReceiverChanged();

            // Expiry is decided by the service at read time; re-read pending cards once they are due.
            var due = interactionCards.Values
                .Where(card => card.NeedsReceiverRefresh || card.IsPending && card.ExpiresAt is { } at && at <= DateTimeOffset.UtcNow)
                .Select(card => card.InteractionId)
                .ToList();
            if (due.Count > 0 && !inBackground)
            {
                _ = LoadInteractionsAsync(due);
            }
        };
        // Set this synchronously while the new connection is acquired, before its first await.
        group.BeginHistoryLoad(historyLoadOwner);
    }

    private CancellationToken Lifetime => lifetime.Token;

    private CancellationToken ActivationToken => Lifetime.IsCancellationRequested ? Lifetime : branchActivationCts.Token;

    private CancellationToken ResetActivationToken()
    {
        var previous = branchActivationCts;
        branchActivationCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        previous.Dispose();
        return branchActivationCts.Token;
    }

    private static void ObserveFaulted(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    /// <summary>Loads the first screen and starts following events. Call on the UI thread.</summary>
    public async Task StartAsync()
    {
        try
        {
            // Both first-screen reads go out together. Before the first snapshot the shown branch is
            // the primary one; a window pinned to another branch discards this page in ReadMessagesAsync
            // and the loop below re-reads it after the snapshot applied that branch.
            var snapshotTask = ReadRuntimeSnapshotAsync(Lifetime);
            var speculativeBranch = ShownBranchId;
            var pageVersion = activationVersion;
            long pageCompletedTicks = 0;
            void TrackPageCompletion(Task<PageResult<MessageView>> read)
            {
                Volatile.Write(ref pageCompletedTicks, 0);
                _ = read.ContinueWith(
                    _ => Volatile.Write(ref pageCompletedTicks, Stopwatch.GetTimestamp()),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            var pageTask = ReadMessagesAsync(speculativeBranch, null, null, Lifetime);
            TrackPageCompletion(pageTask);
            ProjectSnapshotView snapshot;
            long snapshotReadOrder;
            long snapshotCompletedTicks;
            try
            {
                (snapshot, snapshotReadOrder) = await snapshotTask;
                snapshotCompletedTicks = Stopwatch.GetTimestamp();
            }
            catch
            {
                // The speculative page is no longer needed; observe it so a cancelled read stays quiet.
                _ = pageTask.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
            if (Lifetime.IsCancellationRequested) return;
            ApplyBranchRuntime(snapshot, snapshotReadOrder);
            if (speculativeBranch != ShownBranchId)
            {
                // The snapshot showed another branch than the page was read for; read it again.
                // (The page can finish before the snapshot, so its own guard cannot catch this.)
                _ = pageTask.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                pageTask = ReadShownMessagesAsync(null, null, Lifetime);
                TrackPageCompletion(pageTask);
                pageVersion = activationVersion;
            }
            PageResult<MessageView> page;
            while (true)
            {
                try
                {
                    page = await pageTask;
                    if (pageVersion != activationVersion) throw new OperationCanceledException(Lifetime);
                    ApplyRuntime(snapshot, snapshotReadOrder);
                    if (await BuildTimelineAsync(snapshot.Tasks, page, expectedVersion: pageVersion)) break;
                    if (suspended || Lifetime.IsCancellationRequested) return;
                    pageVersion = activationVersion;
                    pageTask = ReadShownMessagesAsync(null, null, Lifetime);
                    TrackPageCompletion(pageTask);
                }
                catch (OperationCanceledException) when (!Lifetime.IsCancellationRequested && !suspended)
                {
                    pageVersion = activationVersion;
                    pageTask = ReadShownMessagesAsync(null, null, Lifetime);
                    TrackPageCompletion(pageTask);
                }
            }
            if (Lifetime.IsCancellationRequested)
            {
                return;
            }

            var exactPageCursor = page.EventCursor;
            var baselineCursor = exactPageCursor ?? snapshot.EventCursor;
            if (group.ReadThroughSeq == 0) group.InitializeBranchReadBaseline(baselineCursor);
            if (exactPageCursor is null && snapshot.RecentMessages.Count > 0)
            {
                var recentInBranch = snapshot.RecentMessages
                    .Where(message => (group.FlatMessageTimeline || message.ParentMessageId is null) && InShownBranch(message) && !IsShown(message.MessageId)
                        && (!timelineHasOlderCursor || timelineOldestCreatedAt is null || message.CreatedAt >= timelineOldestCreatedAt.Value))
                    .OrderBy(message => message.CreatedAt)
                    .ToList();
                if (recentInBranch.Count > 0) await AppendNewMessagesAsync(recentInBranch, allowOutOfOrder: true);
            }

            group.ThreadOpener = OpenThreadAsync;
            group.ThreadPreviewOpener = OpenThreadAsync;
            group.ReadMessageMarkers = ReadMessageMarkersAsync;
            group.InvalidateMessageMarkers();
            group.OverviewScopeChanged = OnOverviewScopeChanged;
            loaded = true;
            branchReloadAgain = false;
            runtimeEventCursor = snapshot.EventCursor;
            eventCursor = baselineCursor;
            unreadReplayThrough = baselineCursor;
            branchPageCursors[BranchBucketKey(ShownBranchId)] = baselineCursor;
            shownRootSeq = Math.Max(shownRootSeq, baselineCursor);
            var pageCompletedAt = Volatile.Read(ref pageCompletedTicks);
            legacyRootGapCheckAfter = exactPageCursor is null && snapshot.EventCursor > 0
                && pageCompletedAt > 0 && pageCompletedAt <= snapshotCompletedTicks
                ? Math.Max(0, snapshot.EventCursor - 16)
                : null;
            unreadReplayAfter = group.ReadThroughSeq > 0 && group.BranchReplayCursor < baselineCursor ? group.BranchReplayCursor : null;
            // A watcher was already following this conversation before its first live snapshot. Events
            // between that watcher's last attention cursor and the page cursor are new, not old history.
            if (attentionReplayAfter is { } attentionAfter && attentionAfter < baselineCursor)
                unreadReplayAfter = Math.Min(unreadReplayAfter ?? attentionAfter, attentionAfter);
            reportStatus(null);
            if (!inBackground)
            {
                freshnessTimer.Start();
            }
            UpdateWorkPolling();
            StartEventPump();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!Lifetime.IsCancellationRequested)
            {
                reportStatus(UiError.From(exception));
            }
        }
        finally
        {
            // Discovering the remembered branch can queue a reload before the initial load
            // finishes. A failed initial read has no reload worker to release its loading owner.
            if (!loaded || !branchReloadAgain) group.EndHistoryLoad(historyLoadOwner);
        }
    }

    /// <summary>True once the first screen is in; a retry then resyncs instead of rebuilding.</summary>
    public bool IsLoaded => loaded;

    /// <summary>The newest project-event sequence this live connection has applied; opening the chat records it as read-through.</summary>
    public long LastEventSeq => eventCursor;

    /// <summary>The last event already shown on the viewed branch; null until loaded. A watcher continues from here.</summary>
    public long? SeenCursor
    {
        get
        {
            if (!loaded) return null;
            PruneAppliedMessages();
            var bucket = unappliedByBranch.GetValueOrDefault(BranchBucketKey(ShownBranchId));
            return bucket is null || bucket.Count == 0 ? eventCursor : bucket.Keys.Min() - 1;
        }
    }

    private void PruneAppliedMessages()
    {
        var branch = ShownBranchId;
        if (!unappliedByBranch.TryGetValue(BranchBucketKey(branch), out var bucket) || bucket.Count == 0) return;
        foreach (var seq in bucket.Where(entry => IsShown(entry.Value)).Select(entry => entry.Key).ToList())
        {
            // A consumed event is read only after its queried root reached this timeline. In
            // particular, a blocked page must remain unread when handed to a background watcher.
            shownRootSeq = Math.Max(shownRootSeq, seq);
            fastRootSeqs.Remove(bucket[seq]);
            if (!suspended && !inBackground)
            {
                if (branch is { } shownBranch) group.MarkBranchRead(shownBranch, seq);
                else group.NoteUnbranchedMessage(seq, isRead: true);
            }
            bucket.Remove(seq);
        }
    }

    /// <summary>Keep the loaded timeline and its callbacks, but let the unread watcher own the stream.</summary>
    public Task SuspendAsync()
    {
        suspended = true;
        modelPicker?.SetPaused(true);
        foreach (var entry in memberModelPickers.Values) entry.Picker.SetPaused(true);
        group.WorkspaceSessions?.SuspendRemoteResources();
        activationVersion++;
        ResetActivationToken();
        SetBackground(true);
        UpdateWorkPolling();
        group.Thread = null;
        StopEventPump();
        while (pendingEvents.TryDequeue(out var pendingEvent)) { }
        ClearPendingFastFetch();
        return eventPump;
    }

    /// <summary>Continue the same loaded conversation, retaining member/card identity and paged history.</summary>
    public async Task ResumeAsync(bool background)
    {
        if (!suspended || Lifetime.IsCancellationRequested)
        {
            return;
        }

        suspended = false;
        modelPicker?.SetPaused(background);
        foreach (var entry in memberModelPickers.Values) entry.Picker.SetPaused(background);
        group.WorkspaceSessions?.ResumeRemoteResources();
        var version = ++activationVersion;
        ResetActivationToken();
        var stopped = eventPump;
        SetBackground(background);
        UpdateWorkPolling();
        await stopped;
        if (version == activationVersion && !suspended && !Lifetime.IsCancellationRequested)
        {
            if (branchReloadAgain) await ReloadForBranchAsync();
            StartEventPump();
        }
    }

    private void StartEventPump()
    {
        StopEventPump();
        var source = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        eventLifetime = source;
        var after = Math.Min(SeenCursor ?? eventCursor, Math.Max(0, runtimeEventCursor));
        if (unreadReplayAfter is { } unreadAfter) after = Math.Min(after, unreadAfter);
        if (legacyRootGapCheckAfter is { } legacyAfter) after = Math.Min(after, legacyAfter);
        eventPump = Task.Run(() => PumpEventsAsync(after, source.Token));
    }

    private void StopEventPump()
    {
        var source = eventLifetime;
        eventLifetime = null;
        if (source is null) return;
        source.Cancel();
        _ = eventPump.ContinueWith(_ => source.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Re-reads members, runs, tasks and usage; used after changes that emit no event (e.g. a new member).</summary>
    public Task RefreshAsync() => RefreshGatedAsync(messages: false, runtime: true);

    private async Task<string?> RemoveMemberAsync(Guid agentId)
    {
        var key = Guid.NewGuid().ToString("N");
        try
        {
            await gateway.AdminAsync(admin => admin.RemoveProjectMemberAsync(projectId, agentId,
                new CommandOptions { IdempotencyKey = $"leave-{key}" }));
            // The removal event may arrive after a same-name replacement has been created.
            branchMembersCache = null;
            await gateway.AdminAsync(admin => admin.SetAgentProjectAccessAsync(projectId, agentId,
                new SetAgentProjectAccessCommand { Granted = false }, new CommandOptions { IdempotencyKey = $"revoke-{key}" }));
            await RefreshAsync();
            return null;
        }
        catch (Exception exception)
        {
            return UiError.From(exception).Message;
        }
    }

    internal ActivityAttributionLoader AttributionLoader => attributionLoader;
    internal ChatActivitySnapshotLoader SnapshotLoader => snapshotLoader;
    internal TimelineActivitiesViewModel TimelineActivities => timelineActivities;

    private bool HasMoreOlderHistory => olderCursor is not null || snapshotLoader.HasMoreHistory || timelineActivities.HasMoreHistory;

    private void OnTimelineActivitiesChanged()
    {
        SyncHistoryEdgeHasMore();
        attributionLoader.RequestRefresh();
    }

    private void OnAttributionsApplied() => snapshotLoader.RequestRefresh();
    private void OnSnapshotHistoryStateChanged(object? sender, EventArgs args) => SyncHistoryEdgeHasMore();

    private void SyncHistoryEdgeHasMore()
    {
        if (edge is null) return;
        var hasMore = HasMoreOlderHistory;
        if (edge.HasMore != hasMore)
        {
            edge.HasMore = hasMore;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Catches up after a reported failure without discarding paged history or the reading position.</summary>
    public Task ResyncAsync()
    {
        recoveryTimer.Stop();
        if (inBackground || suspended || Lifetime.IsCancellationRequested) return Task.CompletedTask;
        group.FlatMessageTimeline = gateway.SupportsFlatMessageTimeline;
        if (pendingFastReplyThreads.Count > 0) ScheduleFastMessageFetch();
        attributionLoader.OnReconnect();
        snapshotLoader.OnReconnect();
        return Task.WhenAll(RefreshGatedAsync(messages: true, runtime: true), RefreshThreadAsync(), branches.RefreshSessionsAsync());
    }

    private void ScheduleRecovery()
    {
        if (!inBackground && !suspended && !Lifetime.IsCancellationRequested && !recoveryTimer.IsEnabled)
            recoveryTimer.Start();
    }

    /// <summary>
    /// Minimized or in the tray: keep following the stream (cursors, reply counts) but stop querying
    /// and stop the freshness timer; coming back resyncs once, keeping paged history and the reading
    /// position.
    /// </summary>
    public void SetBackground(bool background)
    {
        if (inBackground == background)
        {
            return;
        }

        inBackground = background;
        refreshVisibilityVersion++;
        group.Thinking.SetPaused(background);
        modelPicker?.SetPaused(background || suspended);
        foreach (var entry in memberModelPickers.Values) entry.Picker.SetPaused(background || suspended);
        turnControls.SetPaused(background);
        branches.SetPaused(background || suspended);
        UpdateWorkPolling();
        if (background)
        {
            pendingRefresh?.Completion.TrySetResult();
            pendingRefresh = null;
            freshnessTimer.Stop();
            runtimeTimer.Stop();
            runtimeRefreshPending = false;
            recoveryTimer.Stop();
            pendingThreadRefresh.Clear();
            ClearPendingFastFetch();
            return;
        }

        if (!loaded)
        {
            return;
        }

        freshnessTimer.Start();

        // Freshness ages with time alone, so this re-reads even when no event arrived meanwhile.
        _ = ResyncAsync();

        // Card events were skipped while hidden; re-read every card that can still change.
        _ = LoadInteractionsAsync(interactionCards.Values
            .Where(card => !card.IsLoaded || card.IsPending || card.IsAnswered)
            .Select(card => card.InteractionId)
            .ToList());
        ReloadOpenDecisionCards();
    }

    /// <summary>Cancels loading, timers and the event stream; the token source stays undisposed so late callbacks can still check it.</summary>
    public void Dispose()
    {
        group.EndHistoryLoad(historyLoadOwner);
        StopEventPump();
        lifetime.Cancel();
        branchActivationCts.Dispose();
        pendingRefresh?.Completion.TrySetResult();
        pendingRefresh = null;
        group.WorkspaceSessions?.CloseRemoteResources();
        turnControls.Dispose();
        workPoller.Dispose();
        backgroundPoller.Dispose();
        failurePoller.Dispose();
        timelineActivities.Changed -= OnTimelineActivitiesChanged;
        attributionLoader.AttributionsApplied -= OnAttributionsApplied;
        if (ReferenceEquals(group.TimelineActivities, timelineActivities))
            group.SetTimelineActivities(null);
        timelineActivities.Dispose();
        attributionLoader.Dispose();
        snapshotLoader.HistoryStateChanged -= OnSnapshotHistoryStateChanged;
        snapshotLoader.Dispose();
        group.ThreadOpener = null;
        group.ThreadPreviewOpener = null;
        if (group.ReadMessageMarkers?.Target == this)
        {
            group.ReadMessageMarkers = null;
            group.InvalidateMessageMarkers();
        }
        group.Thread = null;
        group.OverviewScopeChanged = null;
        if (group.RemoveMemberHandler?.Target == this) group.RemoveMemberHandler = null;
        historicalAuthors.Clear();
        timelineReferences.Clear();
        DisposeBranches();
        group.Thinking.Reset();
        runtimeTimer.Stop();
        freshnessTimer.Stop();
        recoveryTimer.Stop();
        pendingThreadRefresh.Clear();
        ClearPendingFastFetch();
    }

    private void BeginTimelineRebuildStaging(Guid branchKey)
    {
        if (timelineRebuildBranchKey == branchKey) return;
        if (timelineRebuildBranchKey is not null) FlushAbandonedStagedEvents();
        else stagedRebuildEvents.Clear();
        timelineRebuildBranchKey = branchKey;
    }

    private void FlushAbandonedStagedEvents()
    {
        if (stagedRebuildEvents.Count == 0) return;
        foreach (var (ev, _) in stagedRebuildEvents)
        {
            if (ev.Type == "message.created" && !IsRetriedEvent(ev) && AuthorOf(ev) is not null
                && BranchOfEvent(ev) is { } branch)
            {
                group.NoteBranchMessage(branch, ev.Seq, isRead: branches.IsForeground(branch));
            }
        }
        stagedRebuildEvents.Clear();
    }

    private IReadOnlyList<(ProjectEventView Event, long Generation)> CompleteTimelineRebuildStaging(Guid branchKey, long? exactCursor)
    {
        if (timelineRebuildBranchKey != branchKey) return [];
        var replayed = stagedRebuildEvents
            .Where(entry => exactCursor is null || entry.Event.Seq > exactCursor.Value)
            .ToList();
        stagedRebuildEvents.Clear();
        timelineRebuildBranchKey = null;
        return replayed;
    }

    private void AbortTimelineRebuildStaging()
    {
        FlushAbandonedStagedEvents();
        timelineRebuildBranchKey = null;
    }

    private bool HasUnappliedRootsOnShownBranch() =>
        unappliedByBranch.TryGetValue(BranchBucketKey(ShownBranchId), out var bucket) && bucket.Count > 0;

    /// <summary>Rows built per pass before the first screen yields to layout and input.</summary>
    private const int TimelineChunkSize = 32;

    private async Task<bool> BuildTimelineAsync(IReadOnlyList<TaskSummaryView> tasks, PageResult<MessageView> page, bool keepUnsent = true, int? expectedVersion = null)
    {
        var version = expectedVersion ?? activationVersion;
        var branch = ShownBranchId;
        bool Current() => !Lifetime.IsCancellationRequested && !suspended && version == activationVersion && branch == ShownBranchId;
        if (!Current()) return false;
        // Build the first visible projection from resolved card states. Each late state change can
        // otherwise replace a run of individual rows with one collapsed approval row.
        timelineHasExactCursor = page.EventCursor is not null;
        page = page with { Items = page.Items.Where(InShownBranch).ToList() };
        page = await PrepareHistoryCardsAsync(page, Lifetime);
        if (!Current()) return false;
        // Unconfirmed local messages may already be on the server; retain them unless this page proves the identity.
        // (a branch switch instead hands failed ones back to the composer, see ReloadForBranchAsync).
        var unsent = keepUnsent ? group.Items.OfType<MessageItemViewModel>().Where(message => message.IsMine && message.MessageId is null).ToList() : [];
        timelineBuildSends = unsent;
        foreach (var message in unsent) message.IsTimelineBuildAttached = true;
        try
        {
            bool Interrupted()
            {
                foreach (var message in unsent.Where(message => message.MessageId is null && message.IsFailed)) group.RestoreDetachedSend(message);
                return false;
            }
            foreach (var message in page.Items) ConfirmLocalMessage(unsent, message);
            timelineBranchId = ShownBranchId;

            historicalAuthors.Clear();
            timelineReferences.Clear();
            group.ResetTimeline(timelineBranchId);
            contiguousRootIds.Clear();
            fastRootSeqs.Clear();
            shownRootSeq = 0;
            rootGapOpen = false;
            interactionCards.Clear();
            interactionReads.Clear();
            proposalCards.Clear();
            approvalCards.Clear();
            olderCursor = page.NextCursor;
            timelineHasOlderCursor = olderCursor is not null;
            edge = new HistoryEdgeViewModel(LoadOlderAsync) { HasMore = HasMoreOlderHistory };
            group.Items.Add(edge);

            var ordered = page.Items.DistinctBy(message => message.MessageId).OrderBy(message => message.CreatedAt).ThenBy(message => message.MessageId).ToList();
            timelineOldestCreatedAt = ordered.Count > 0 ? ordered[0].CreatedAt : null;
            // Delegations are shown in their catalogue, independently of chat paging.
            // Build in chunks so a long first page leaves the window responsive while it fills.
            for (var index = 0; index < ordered.Count;)
            {
                // Under the switch cover project just once. Otherwise yield between complete chunks.
                var end = group.IsHistoryLoading ? ordered.Count : Math.Min(index + TimelineChunkSize, ordered.Count);
                using (group.DeferChatStreamRefresh())
                {
                    for (; index < end; index++)
                    {
                        var message = ordered[index];
                        group.AppendTimeline(ToRoot(message), message.CreatedAt);
                    }
                }
                if (index < ordered.Count)
                {
                    await Dispatcher.Yield(DispatcherPriority.Background);
                    if (!Current()) return Interrupted();
                }
            }

            if (!Current()) return Interrupted();
            foreach (var message in unsent.Where(message => !message.IsRecoveredToComposer &&
                (message.MessageId is not { } id || !IsShown(id))))
            {
                group.AppendTimeline(message, message.CreatedAt);
            }

            await LinkTimelineRepliesAsync(ordered);
            if (!Current()) return Interrupted();
            NoteFriendMessages(page.Items);
            contiguousRootIds.UnionWith(page.Items.Where(InShownBranch).Select(m => m.MessageId));
            PruneAppliedMessages();
            LoadUnloadedDecisionCards();
            group.RebindOpenThreadRoots();
            attributionLoader.RequestRefresh();
            snapshotLoader.RequestRefresh();
            return Current();
        }
        finally { ReleaseTimelineBuildSends(); }
    }

    /// <summary>A friend's stored message ends a "思考中" turn that began before it.</summary>
    private void NoteFriendMessages(IEnumerable<MessageView> messages)
    {
        foreach (var message in messages)
        {
            if (InShownBranch(message) && message.AuthorAgentId is { } agentId)
            {
                group.Thinking.MessageArrived(agentId, message.CreatedAt);
            }
        }
    }

    private async Task LoadOlderAsync()
    {
        try
        {
            var version = activationVersion;
            var token = ActivationToken;
            await historyGate.WaitAsync(token);
            try { VerifyNavigation(version, token); await LoadOlderCoreAsync(token, version); }
            finally { historyGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The owning edge displays the fixed UI error. */ }
    }

    private async Task LoadOlderCoreAsync(CancellationToken cancellationToken, int version)
    {
        if (edge is null || !HasMoreOlderHistory || edge.IsLoading)
        {
            return;
        }

        var loadingEdge = edge;
        edge.HasPaged = true;
        edge.IsLoading = true;
        edge.Error = null;
        try
        {
            if (olderCursor is { } cursor)
            {
                var page = await ReadShownMessagesAsync(cursor, null, cancellationToken);
                VerifyNavigation(version, cancellationToken);
                page = await PrepareHistoryCardsAsync(page, cancellationToken);
                VerifyNavigation(version, cancellationToken);
                if (!ReferenceEquals(edge, loadingEdge) || olderCursor != cursor)
                    throw new OperationCanceledException(cancellationToken);
                if (page.NextCursor is not null && (page.NextCursor == cursor ||
                    (!group.FlatMessageTimeline && page.Items.All(message => IsShown(message.MessageId)))))
                    throw new InvalidOperationException(Loc.T("Conn.0005"));

                olderCursor = page.NextCursor;
                var older = page.Items
                    .DistinctBy(message => message.MessageId)
                    .Where(message => InShownBranch(message) && !IsShown(message.MessageId)
                        && !ConfirmLocalMessage(group.UnconfirmedTimelineMessages, message))
                    .Select(message => (Item: ToRoot(message), At: message.CreatedAt))
                    .ToList();
                contiguousRootIds.UnionWith(page.Items.Where(InShownBranch).Select(m => m.MessageId));
                group.PrependTimeline(older.OrderBy(entry => entry.At).ToList(), group.Items.IndexOf(edge));
                group.RebindOpenThreadRoots();
                await LinkTimelineRepliesAsync(page.Items);
                VerifyNavigation(version, cancellationToken);
                LoadUnloadedDecisionCards();
                attributionLoader.RequestRefresh();
                if (snapshotLoader.HasMoreHistory)
                    await snapshotLoader.LoadOlderAsync(cancellationToken, throwOnError: false);
            }
            else if (snapshotLoader.HasMoreHistory)
            {
                // Messages already reached the start of the branch, but older durable activity snapshots remain.
                await snapshotLoader.LoadOlderAsync(cancellationToken, throwOnError: true);
                VerifyNavigation(version, cancellationToken);
                if (!ReferenceEquals(edge, loadingEdge))
                    throw new OperationCanceledException(cancellationToken);
                attributionLoader.RequestRefresh();
            }

            if (timelineActivities.HasMoreHistory)
            {
                VerifyNavigation(version, cancellationToken);
                await timelineActivities.LoadOlderAsync(cancellationToken);
                VerifyNavigation(version, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            loadingEdge.Error = UiError.From(exception).Message;
            throw;
        }
        finally
        {
            loadingEdge.IsLoading = false;
            SyncHistoryEdgeHasMore();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>Background: follows the stream from the snapshot cursor; reconnects from the last seen seq on failure.</summary>
    private async Task PumpEventsAsync(long after, CancellationToken cancellationToken)
    {
        var failing = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var streamGeneration = gateway.Generation;
                await foreach (var projectEvent in gateway.Events.ReadAsync(projectId, after, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    after = projectEvent.Seq;
                    pendingEvents.Enqueue((projectEvent, streamGeneration));
                    if (failing)
                    {
                        // The stream is back: clear the notice and catch up on anything missed meanwhile.
                        failing = false;
                        Post(() =>
                        {
                            if (cancellationToken.IsCancellationRequested) return;
                            reportStatus(null);
                            _ = ResyncAsync();
                        });
                    }

                    ScheduleDrain();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                failing = true;
                Post(() =>
                {
                    if (cancellationToken.IsCancellationRequested) return;
                    reportStatus(UiError.From(exception));
                    // An idle stream can reconnect without ever yielding an event.
                    ScheduleRecovery();
                });
                try
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Runs on the UI thread unless this connection was disposed in the meantime.</summary>
    private void Post(Action action) => _ = dispatcher.InvokeAsync(() =>
    {
        if (!Lifetime.IsCancellationRequested)
        {
            action();
        }
    });

    /// <summary>First event drains immediately without fixed 150ms sleep; back-to-back bursts coalesce briefly.</summary>
    private void ScheduleDrain()
    {
        Interlocked.Exchange(ref drainDirty, 1);
        if (Interlocked.Exchange(ref drainScheduled, 1) == 1)
        {
            return;
        }

        Post(() => _ = RunDrainLoopAsync());
    }

    private async Task RunDrainLoopAsync()
    {
        if (Interlocked.Exchange(ref drainRunning, 1) == 1)
        {
            return;
        }
        try
        {
            while (!suspended && !Lifetime.IsCancellationRequested &&
                   Interlocked.Exchange(ref drainDirty, 0) == 1)
            {
                await DrainAsync();
                if (Volatile.Read(ref drainDirty) == 1 || !pendingEvents.IsEmpty)
                {
                    await Task.Delay(CoalesceWindow, Lifetime);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref drainRunning, 0);
            Interlocked.Exchange(ref drainScheduled, 0);
            if (!suspended && !Lifetime.IsCancellationRequested &&
                (Volatile.Read(ref drainDirty) == 1 || !pendingEvents.IsEmpty))
            {
                ScheduleDrain();
            }
        }
    }

    private async Task DrainAsync()
    {
        if (suspended || Lifetime.IsCancellationRequested)
        {
            return;
        }
        var batch = new List<(ProjectEventView Event, long Generation)>();
        while (pendingEvents.TryDequeue(out var pendingEvent)) batch.Add(pendingEvent);
        if (batch.Count == 0) return;
        await ProcessEventsAsync(batch);
    }

    private async Task ProcessEventsAsync(IEnumerable<(ProjectEventView Event, long Generation)> events)
    {
        if (suspended || Lifetime.IsCancellationRequested)
        {
            return;
        }
        var messages = false;
        var runtime = false;
        var fastRootQueued = false;
        var fastReplyQueued = false;
        var changedThreads = new HashSet<ThreadViewModel>();
        var interactions = new HashSet<Guid>();
        var proposals = new HashSet<Guid>();
        var approvals = new HashSet<Guid>();
        var receiverChanged = false;
        var receiverReported = false;
        var branchMembersDirty = false;
        var modelSettingsChanged = false;
        var modelConfigChanged = false;
        foreach (var pendingEvent in events)
        {
            var projectEvent = pendingEvent.Event;
            eventCursor = Math.Max(eventCursor, projectEvent.Seq);
            if (projectEvent.Type != "message.created" && projectEvent.Seq <= runtimeEventCursor)
            {
                // Snapshot already contains non-message state up to runtimeEventCursor; preserve deletions for unread
                // and let branch sessions still re-read when a receiver report raced with GetSnapshotAsync.
                if (projectEvent.Type == "conversation.branch_deleted") group.ForgetBranchUnread(projectEvent.EntityId);
                if (projectEvent.Type == "receiver.reported") receiverChanged = true;
                continue;
            }
            if (projectEvent.Type != "message.created")
            {
                runtimeEventCursor = Math.Max(runtimeEventCursor, projectEvent.Seq);
            }
            // The message page already contains message state through unreadReplayThrough. Replay old message
            // references solely for persisted per-branch unread positions (when unreadReplayAfter is active);
            // never replay old cards or reply tallies.
            if (projectEvent.Type == "message.created" && projectEvent.Seq <= unreadReplayThrough)
            {
                if (unreadReplayAfter is { } replayAfter && projectEvent.Seq > replayAfter)
                {
                    if (!IsRetriedEvent(projectEvent) && AuthorOf(projectEvent) is not null)
                    {
                        if (attentionReplayAfter is { } attentionAfter && projectEvent.Seq > attentionAfter)
                            incomingMention?.Invoke(group, projectEvent, pendingEvent.Generation);
                        if (BranchOfEvent(projectEvent) is { } replayBranch)
                            group.NoteBranchMessage(replayBranch, projectEvent.Seq, isRead: replayBranch == ShownBranchId
                                ? !inBackground && !suspended : branches.IsForeground(replayBranch));
                        else group.NoteUnbranchedMessage(projectEvent.Seq, isRead: !inBackground && !suspended);
                    }
                    unreadReplayAfter = Math.Max(replayAfter, projectEvent.Seq);
                }
                if (legacyRootGapCheckAfter is { } legacyAfter && projectEvent.Seq > legacyAfter
                    && (group.FlatMessageTimeline || ReplyOf(projectEvent) is null) && !IsShown(projectEvent.EntityId)
                    && (BranchOfEvent(projectEvent) is not { } legacyBranch || branches.IsActive(legacyBranch)))
                {
                    _ = VerifyAndAppendLegacyGapRootAsync(projectEvent.EntityId, activationVersion, ShownBranchId);
                }
                if (legacyRootGapCheckAfter is not null && projectEvent.Seq >= unreadReplayThrough)
                    legacyRootGapCheckAfter = null;
                continue;
            }
            unreadReplayAfter = null;
            if (projectEvent.Type == "message.created")
            {
                var eventBranch = BranchOfEvent(projectEvent);
                var eventBranchKey = BranchBucketKey(eventBranch);
                var inViewedBranch = eventBranch is null || eventBranch == ShownBranchId;
                if (branchPageCursors.TryGetValue(eventBranchKey, out var branchWatermark) && projectEvent.Seq <= branchWatermark)
                {
                    // That branch's own message page already covers up through branchWatermark; keep global stream
                    // progression intact for other branches while avoiding duplicate fast-fetch/reply counting on this one.
                    if (!IsRetriedEvent(projectEvent) && AuthorOf(projectEvent) is not null && eventBranch is { } b
                        && inViewedBranch && !inBackground && !suspended)
                    {
                        group.NoteBranchMessage(b, projectEvent.Seq, isRead: true);
                    }
                    continue;
                }
                if (inViewedBranch && timelineRebuildBranchKey is { } rebuildingKey && rebuildingKey == BranchBucketKey(ShownBranchId))
                {
                    // Stage live messages while the viewed branch's timeline page is rebuilding so BuildTimelineAsync's reset
                    // never wipes out concurrently committed items or marks them applied prematurely.
                    if (AuthorOf(projectEvent) is { } stagedAuthor && branches.IsActive(eventBranch))
                        group.Thinking.MessageArrived(stagedAuthor, projectEvent.CreatedAt);
                    if ((group.FlatMessageTimeline || ReplyOf(projectEvent) is null) && !IsShown(projectEvent.EntityId))
                        UnappliedFor(ShownBranchId)[projectEvent.Seq] = projectEvent.EntityId;
                    stagedRebuildEvents.Add(pendingEvent);
                    continue;
                }
                if (AuthorOf(projectEvent) is { } author)
                {
                    if (branches.IsActive(eventBranch)) group.Thinking.MessageArrived(author, projectEvent.CreatedAt);
                    // Rule 7: only a branch no foreground window shows receives an unread mark.
                    if (!IsRetriedEvent(projectEvent))
                    {
                        incomingMention?.Invoke(group, projectEvent, pendingEvent.Generation);
                        var foreground = !inBackground && !suspended;
                        var readReady = (!group.FlatMessageTimeline && ReplyOf(projectEvent) is not null) || IsShown(projectEvent.EntityId);
                        if (eventBranch is { } branch)
                        {
                            if (!foreground || branch != ShownBranchId || readReady)
                                group.NoteBranchMessage(branch, projectEvent.Seq, isRead: branch == ShownBranchId
                                    ? foreground && readReady : branches.IsForeground(branch));
                        }
                        else if (!foreground || readReady) group.NoteUnbranchedMessage(projectEvent.Seq, isRead: foreground && readReady);
                    }
                }

                // A flat reply participates in the same delivery, replay and read-through tracking as a root.
                var replyEvent = ReplyOf(projectEvent);
                if (replyEvent is { } reply)
                {
                    if (inViewedBranch)
                    {
                        CountReply(reply.ThreadId, reply.MessageId, reply.Mine);
                        group.InvalidateMessageMarkers(reply.ThreadId);
                        if (group.FindInlineThread(reply.ThreadId) is { } open)
                        {
                            if (open.Root.IsThreadFolded)
                            {
                                open.NeedsRefresh = true;
                            }
                            else if (!open.IsShown(reply.MessageId))
                            {
                                if (!pointFetchSupported)
                                    changedThreads.Add(open);
                                else
                                {
                                    EnqueueFastReply(reply.MessageId, reply.ThreadId);
                                    fastReplyQueued = true;
                                }
                            }
                        }
                        if (!group.FlatMessageTimeline && pointFetchSupported && !IsShown(reply.MessageId)
                            && group.FindInlineThread(reply.ThreadId) is not { Root.IsThreadFolded: false })
                        {
                            // A legacy history page has roots only. A live reply can still be read by id.
                            EnqueueFastReply(reply.MessageId, reply.ThreadId);
                            fastReplyQueued = true;
                        }
                        // 2026-11-10 一期 R6: the chat navigator shows the replying friend's avatar until the root is seen.
                        if (!IsRetriedEvent(projectEvent) && !reply.Mine && AuthorOf(projectEvent) is { } replier && branches.IsActive(eventBranch) && FindMember(replier) is { } friend)
                            group.NoteFriendReply(reply.ThreadId, friend, reply.MessageId);
                    }
                }
                if (replyEvent is not null && !group.FlatMessageTimeline) continue;
                if (inViewedBranch)
                {
                    if (IsShown(projectEvent.EntityId))
                    {
                        shownRootSeq = Math.Max(shownRootSeq, projectEvent.Seq);
                    }
                    else
                    {
                        UnappliedFor(ShownBranchId)[projectEvent.Seq] = projectEvent.EntityId;
                        if (pointFetchSupported)
                        {
                            EnqueueFastRoot(projectEvent.EntityId, projectEvent.Seq);
                            fastRootQueued = true;
                        }
                        else
                        {
                            messages = true;
                        }
                    }
                }
                else
                {
                    // Background-branch root arrival: record in that branch's isolated unapplied bucket without waking shown-branch fetches.
                    UnappliedFor(eventBranch)[projectEvent.Seq] = projectEvent.EntityId;
                }
            }
            else if (projectEvent.Type.StartsWith("interaction.", StringComparison.Ordinal))
            {
                // The card's own message arrives as message.created; these only update the card in place.
                interactions.Add(projectEvent.EntityId);
            }
            else if (projectEvent.Type.StartsWith("proposal.", StringComparison.Ordinal))
            {
                // A decision creates its task with its own task.created event, so only the card is re-read here.
                proposals.Add(projectEvent.EntityId);
            }
            else if (projectEvent.Type.StartsWith("execution_approval.", StringComparison.Ordinal))
            {
                approvals.Add(projectEvent.EntityId);
            }
            else if (projectEvent.Type.StartsWith("conversation.branch_", StringComparison.Ordinal))
            {
                // No recipients; desktop refresh only (a change of the shown branch reloads via ViewedBranchChanged).
                branches.ApplyEvent(projectEvent.Type, projectEvent.Payload);
                runtime = true;
            }
            else if (projectEvent.Type is "receiver.model_override_requested" or "receiver.model_override_updated" or "receiver.model_default_updated")
            {
                modelSettingsChanged = true;
                modelConfigChanged = true;
                if (!inBackground && (projectEvent.Type == "receiver.model_default_updated" || BranchOfEvent(projectEvent) == ShownBranchId)
                    && projectEvent.Payload.ValueKind == JsonValueKind.Object
                    && projectEvent.Payload.TryGetProperty("membership_id", out var membership)
                    && membership.ValueKind == JsonValueKind.String && membership.TryGetGuid(out var membershipId))
                {
                    if (modelPicker?.MembershipId == membershipId) _ = modelPicker.RefreshAsync();
                    else if (memberModelPickers.TryGetValue(membershipId, out var entry)) _ = entry.Picker.RefreshAsync();
                    // The configuration event itself refreshes the affected route of the shown branch, so a hover
                    // card follows a real save without waiting for a runtime report (which stays non-forcing).
                    var affected = group.Members.FirstOrDefault(candidate => candidate.MembershipId == membershipId);
                    if (affected is not null) memberRouteModels?.RefreshRoute(affected, ShownBranchId);
                }
            }
            else if (projectEvent.Type == "decision.routing_rules.changed")
            {
                var rulesVersion = projectEvent.Payload.ValueKind == JsonValueKind.Object
                    && projectEvent.Payload.TryGetProperty("version", out var versionProp)
                    && versionProp.ValueKind == JsonValueKind.Number
                    && versionProp.TryGetInt32(out var parsedVersion)
                    ? parsedVersion
                    : int.MaxValue;
                group.NotifyDecisionRulesChanged(rulesVersion);
            }
            else if (projectEvent.Type == "receiver.clone_state_changed"
                || projectEvent.Type is "project.member_added" or "project.member_removed"
                || projectEvent.Type.StartsWith("friend_clone.", StringComparison.Ordinal)
                || projectEvent.Type.StartsWith("friend_clone_", StringComparison.Ordinal))
            {
                receiverChanged = true;
                runtime = true;
                var eventBranch = BranchOfEvent(projectEvent);
                if (eventBranch is null || eventBranch == branchMembersCache?.BranchId)
                    branchMembersCache = null;
                if (gateway.SupportsFriendClones && ShownBranchId is { } dirtyBranch && (eventBranch is null || eventBranch == dirtyBranch))
                    branchMembersDirty = true;
            }
            else
            {
                var isReceiverOrMembership = projectEvent.Type.StartsWith("receiver.", StringComparison.Ordinal)
                    || projectEvent.Type.StartsWith("membership.", StringComparison.Ordinal)
                    || projectEvent.Type.StartsWith("member.", StringComparison.Ordinal);
                receiverChanged |= isReceiverOrMembership;
                receiverReported |= projectEvent.Type == "receiver.reported";
                // An ordinary runtime report does not change the route configuration; the other receiver / membership
                // events (catalog, connector, online state) do, and only those may force a re-read.
                modelConfigChanged |= isReceiverOrMembership && projectEvent.Type != "receiver.reported";
                if (isReceiverOrMembership)
                {
                    var eventBranch = BranchOfEvent(projectEvent);
                    if (eventBranch is null || eventBranch == branchMembersCache?.BranchId)
                        branchMembersCache = null;
                    if (gateway.SupportsFriendClones && ShownBranchId is { } dirtyBranch && (eventBranch is null || eventBranch == dirtyBranch))
                        branchMembersDirty = true;
                }
                runtime = true;
                resourcesDirty |= projectEvent.Type.StartsWith("artifact.", StringComparison.Ordinal);
            }
        }

        if (runtime)
        {
            RequestRuntimeRefresh(immediate: receiverReported);
            if (receiverChanged)
            {
                RefreshModelPickerSoon(modelConfigChanged);
                if (branchMembersDirty && !inBackground && ShownBranchId is { } dirtyBranch)
                {
                    branchMembersCache = null;
                    _ = RefreshBranchMembersAsync(dirtyBranch, forceRefreshRuntime: true);
                }
            }
        }
        if (receiverChanged || modelSettingsChanged) branches.NoteReceiverChanged();

        if (messages || changedThreads.Count > 0 || fastRootQueued || fastReplyQueued) branches.NoteMessages();

        if (inBackground)
        {
            // Nobody is looking: cursors and reply counts are kept, the queries wait for the resync on return.
            return;
        }

        if (fastRootQueued || fastReplyQueued)
        {
            ScheduleFastMessageFetch();
        }

        if (changedThreads.Count > 0)
        {
            pendingThreadRefresh.UnionWith(changedThreads);
            _ = DrainThreadRefreshesAsync();
        }

        var known = interactions.Where(interactionCards.ContainsKey).ToList();
        if (receiverChanged)
        {
            known.AddRange(interactionCards.Values.Where(card => card.NeedsReceiverRefresh).Select(card => card.InteractionId));
            known = known.Distinct().ToList();
        }
        if (known.Count > 0)
        {
            _ = LoadInteractionsAsync(known);
        }

        ReloadDecisionCards(proposals, approvals);

        if (messages)
        {
            await RefreshGatedAsync(messages: true, runtime: false);
        }
    }

    private void EnqueueFastRoot(Guid messageId, long seq)
    {
        fastRootSeqs[messageId] = seq;
        if (pendingFastIdSet.Add(messageId))
            pendingFastRootIds.Add(messageId);
    }

    private void EnqueueFastReply(Guid messageId, Guid threadId)
    {
        pendingFastReplyThreads[messageId] = threadId;
    }

    private void ClearPendingFastFetch()
    {
        pendingFastRootIds.Clear();
        fastRootSeqs.Clear();
        pendingFastReplyThreads.Clear();
        pendingFastIdSet.Clear();
        fastFetchDirty = false;
    }

    private void ScheduleFastMessageFetch()
    {
        fastFetchDirty = true;
        if (fastFetchRunning) return;
        fastFetchRunning = true;
        _ = DrainFastMessageFetchAsync();
    }

    private async Task DrainFastMessageFetchAsync()
    {
        try
        {
            while (!inBackground && !suspended && !Lifetime.IsCancellationRequested)
            {
                fastFetchDirty = false;
                var batchIds = new List<Guid>(MaxFastBatchIds);
                var batchRootIds = new List<Guid>(MaxFastBatchIds);
                var batchReplyPairs = new List<(Guid ReplyId, Guid ThreadId)>();
                var batchReplyThreadIds = new HashSet<Guid>();
                var overflowToFullSync = pendingFastRootIds.Count > MaxFastBatchIds * MaxGapPages;
                if (overflowToFullSync)
                {
                    if (pendingFastRootIds.Count > 0) rootGapOpen = true;
                    foreach (var openThreadId in pendingFastReplyThreads.Values)
                        if (group.FindInlineThread(openThreadId) is { } t) t.HasGap = true;
                    ClearPendingFastFetch();
                    _ = RefreshGatedAsync(messages: true, runtime: false);
                    _ = RefreshThreadAsync();
                    return;
                }

                while (batchIds.Count < MaxFastBatchIds && pendingFastRootIds.Count > 0)
                {
                    var id = pendingFastRootIds[0];
                    pendingFastRootIds.RemoveAt(0);
                    pendingFastIdSet.Remove(id);
                    if (!IsShown(id))
                    {
                        batchIds.Add(id);
                        batchRootIds.Add(id);
                        // An open popup and the flat timeline share one point read for this reply.
                        if (pendingFastReplyThreads.Remove(id, out var threadId))
                        {
                            batchReplyPairs.Add((id, threadId));
                            batchReplyThreadIds.Add(threadId);
                        }
                    }
                }

                if (batchIds.Count < MaxFastBatchIds && pendingFastReplyThreads.Count > 0)
                {
                    foreach (var pair in pendingFastReplyThreads.ToArray())
                    {
                        if (batchIds.Count >= MaxFastBatchIds) break;
                        pendingFastReplyThreads.Remove(pair.Key);
                        if (group.FindInlineThread(pair.Value) is { Root.IsThreadFolded: false } open
                            ? !open.IsShown(pair.Key) : !group.FlatMessageTimeline && !IsShown(pair.Key))
                        {
                            batchIds.Add(pair.Key);
                            batchReplyPairs.Add((pair.Key, pair.Value));
                            batchReplyThreadIds.Add(pair.Value);
                        }
                    }
                }

                if (batchIds.Count == 0)
                {
                    if (!fastFetchDirty && pendingFastRootIds.Count == 0 && pendingFastReplyThreads.Count == 0)
                        break;
                    continue;
                }

                if (!pointFetchSupported)
                {
                    if (batchRootIds.Count > 0) rootGapOpen = true;
                    _ = RefreshGatedAsync(messages: true, runtime: false);
                    if (batchReplyThreadIds.Count > 0)
                    {
                        foreach (var tid in batchReplyThreadIds)
                            if (group.FindInlineThread(tid) is { } t) { t.HasGap = true; pendingThreadRefresh.Add(t); }
                        _ = DrainThreadRefreshesAsync();
                    }
                    continue;
                }

                var version = activationVersion;
                var visibility = refreshVisibilityVersion;
                var branch = ShownBranchId;
                var generation = gateway.Generation;
                IReadOnlyList<MessageView> fetched;
                IReadOnlySet<Guid> missingIds;
                try
                {
                    (fetched, missingIds) = await FetchMessagesByIdsWithFallbackAsync(batchIds, generation, Lifetime);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (NotSupportedException)
                {
                    pointFetchSupported = false;
                    if (batchRootIds.Count > 0) rootGapOpen = true;
                    if (!inBackground && !suspended && version == activationVersion && branch == ShownBranchId)
                    {
                        _ = RefreshGatedAsync(messages: true, runtime: false);
                        foreach (var tid in batchReplyThreadIds)
                            if (group.FindInlineThread(tid) is { } t) { t.HasGap = true; pendingThreadRefresh.Add(t); }
                        if (pendingThreadRefresh.Count > 0) _ = DrainThreadRefreshesAsync();
                    }
                    continue;
                }
                catch (Exception exception)
                {
                    if (!inBackground && !suspended && version == activationVersion
                        && visibility == refreshVisibilityVersion && branch == ShownBranchId
                        && !Lifetime.IsCancellationRequested)
                    {
                        if (batchRootIds.Count > 0) rootGapOpen = true;
                        foreach (var tid in batchReplyThreadIds)
                        {
                            if (group.FindInlineThread(tid) is { } affected)
                            {
                                affected.HasGap = true;
                                affected.Error = UiError.From(exception).Message;
                                affected.NeedsRefresh = true;
                                pendingThreadRefresh.Add(affected);
                            }
                        }
                        reportStatus(UiError.From(exception));
                        ScheduleRecovery();
                    }
                    return;
                }

                if (Lifetime.IsCancellationRequested || inBackground || suspended
                    || version != activationVersion || visibility != refreshVisibilityVersion
                    || branch != ShownBranchId)
                {
                    return;
                }

                if (timelineRebuildBranchKey is { } activeRebuild && activeRebuild == BranchBucketKey(ShownBranchId))
                {
                    // Timeline is resetting on another task; defer fast-path updates until rebuild completes cleanly.
                    return;
                }

                var settledIds = new HashSet<Guid>(missingIds);
                foreach (var item in fetched) settledIds.Add(item.MessageId);
                var hadUnsettledRoot = batchRootIds.Any(id => !settledIds.Contains(id));
                if (hadUnsettledRoot)
                {
                    rootGapOpen = true;
                    ScheduleRecovery();
                }
                foreach (var (replyId, threadId) in batchReplyPairs)
                {
                    if (!settledIds.Contains(replyId) && group.FindInlineThread(threadId) is { } affected)
                    {
                        affected.HasGap = true;
                        affected.NeedsRefresh = true;
                        pendingThreadRefresh.Add(affected);
                        ScheduleRecovery();
                    }
                }

                var ordered = fetched.Where(InShownBranch).OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId).ToList();
                var timeline = ordered.Where(m => group.FlatMessageTimeline || m.ParentMessageId is not { } rootId
                    || group.FindInlineThread(rootId) is not { Root.IsThreadFolded: false }).ToList();
                var replies = ordered.Where(m => m.ParentMessageId is not null).ToList();

                if (timeline.Count > 0)
                {
                    if (timeline.Any(m => m.Kind == "interaction" && m.InteractionId.HasValue && m.DesktopInteraction is null))
                    {
                        var prepared = await PrepareHistoryCardsAsync(new PageResult<MessageView> { Items = timeline }, Lifetime);
                        if (Lifetime.IsCancellationRequested || inBackground || suspended
                            || version != activationVersion || visibility != refreshVisibilityVersion
                            || branch != ShownBranchId)
                        {
                            return;
                        }
                        timeline = prepared.Items.ToList();
                    }
                    await AppendNewMessagesAsync(timeline);
                    if (Lifetime.IsCancellationRequested || inBackground || suspended || version != activationVersion
                        || visibility != refreshVisibilityVersion || branch != ShownBranchId) return;
                }

                var appendedReplies = new List<(ThreadViewModel Thread, MessageItemViewModel Reply)>();
                foreach (var reply in replies)
                {
                    ConfirmLocalMessage(group.UnconfirmedTimelineMessages, reply);
                    var rootId = reply.ParentMessageId ?? reply.ThreadId;
                    if (group.FindInlineThread(rootId) is not { } open) continue;
                    if (open.Root.IsThreadFolded)
                    {
                        open.NeedsRefresh = true;
                        continue;
                    }
                    if (open.IsShown(reply.MessageId)) continue;
                    CountReply(open.RootId, reply.MessageId, mine: reply.AuthorAgentId is null);
                    if (ConfirmLocalMessage(open.UnconfirmedReplies, reply)) continue;

                    var item = ToReply(reply);
                    item.IsNew = true;
                    open.Append(item);
                    appendedReplies.Add((open, item));
                    if (!open.HasGap && !pendingFastReplyThreads.Values.Contains(open.RootId))
                        open.MarkContiguous([reply.MessageId]);
                }

                foreach (var topic in appendedReplies.GroupBy(item => item.Thread))
                    await LinkThreadRepliesAsync(topic.Key, topic.Select(item => item.Reply),
                        () => version == activationVersion && visibility == refreshVisibilityVersion && branch == ShownBranchId,
                        ActivationToken);

                reportStatus(null);
            }
        }
        finally
        {
            fastFetchRunning = false;
            if (!inBackground && !suspended && !Lifetime.IsCancellationRequested
                && (fastFetchDirty || pendingFastRootIds.Count > 0 || pendingFastReplyThreads.Count > 0))
            {
                ScheduleFastMessageFetch();
            }
        }
    }

    private async Task<(IReadOnlyList<MessageView> Items, IReadOnlySet<Guid> MissingIds)> FetchMessagesByIdsWithFallbackAsync(
        IReadOnlyList<Guid> ids, long generation, CancellationToken cancellationToken)
    {
        if (ids.Count == 1)
        {
            try
            {
                var single = await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, ids[0], ct), cancellationToken);
                return ([single], new HashSet<Guid>());
            }
            catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
            {
                var missing = new HashSet<Guid> { ids[0] };
                await RunOnDispatcherAsync(() => RemoveMissingUnappliedId(ids[0]));
                return ([], missing);
            }
            catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
            {
                throw new NotSupportedException("GetMessageAsync is unavailable.", exception);
            }
        }

        if (batchLookupUnavailableGeneration != generation)
        {
            try
            {
                var page = await gateway.QueryAsync((queries, ct) => queries.GetMessagesByIdsAsync(projectId, ids, ct), cancellationToken);
                return (page.Items, new HashSet<Guid>());
            }
            catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.UnsupportedCapability or BusinessErrorCodes.UnsupportedContractVersion)
            {
                batchLookupUnavailableGeneration = generation;
            }
            catch (NotSupportedException)
            {
                batchLookupUnavailableGeneration = generation;
            }
        }

        var results = new ConcurrentBag<MessageView>();
        var missingIds = new ConcurrentBag<Guid>();
        try
        {
            await Parallel.ForEachAsync(ids, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken
            }, async (id, token) =>
            {
                try
                {
                    var item = await gateway.QueryAsync((queries, ct) => queries.GetMessageAsync(projectId, id, ct), token);
                    results.Add(item);
                }
                catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.NotFound)
                {
                    missingIds.Add(id);
                }
                catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.UnsupportedCapability)
                {
                    throw new NotSupportedException("GetMessageAsync is unavailable.", exception);
                }
            });
        }
        finally
        {
            if (!missingIds.IsEmpty)
            {
                var snapshot = missingIds.ToArray();
                await RunOnDispatcherAsync(() =>
                {
                    foreach (var id in snapshot) RemoveMissingUnappliedId(id);
                });
            }
        }
        return (results.ToList(), missingIds.ToHashSet());
    }

    private Task RunOnDispatcherAsync(Action action)
    {
        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return dispatcher.InvokeAsync(action).Task;
    }

    private void RemoveMissingUnappliedId(Guid messageId)
    {
        fastRootSeqs.Remove(messageId);
        foreach (var bucket in unappliedByBranch.Values)
        {
            foreach (var seq in bucket.Where(pair => pair.Value == messageId).Select(pair => pair.Key).ToList())
                bucket.Remove(seq);
        }
    }

    private static Guid? BranchOfEvent(ProjectEventView projectEvent) =>
        projectEvent.Payload.ValueKind == JsonValueKind.Object
        && projectEvent.Payload.TryGetProperty("branch_id", out var branch)
        && branch.ValueKind == JsonValueKind.String && branch.TryGetGuid(out var branchId)
            ? branchId
            : null;

    private static bool IsRetriedEvent(ProjectEventView projectEvent) => projectEvent.Payload.ValueKind == JsonValueKind.Object
        && projectEvent.Payload.TryGetProperty("retry_of_event_id", out var original)
        && original.ValueKind == JsonValueKind.String && original.TryGetGuid(out _);

    private static Guid? AuthorOf(ProjectEventView projectEvent) =>
        projectEvent.Payload.ValueKind == JsonValueKind.Object
        && projectEvent.Payload.TryGetProperty("author_agent_id", out var author)
        && author.ValueKind == JsonValueKind.String && author.TryGetGuid(out var agentId)
            ? agentId
            : null;

    private static (Guid ThreadId, Guid MessageId, bool Mine)? ReplyOf(ProjectEventView projectEvent)
    {
        var payload = projectEvent.Payload;
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("thread_id", out var thread) || !thread.TryGetGuid(out var threadId)
            || !payload.TryGetProperty("message_id", out var message) || !message.TryGetGuid(out var messageId)
            || threadId == messageId)
        {
            return null;
        }

        var mine = !payload.TryGetProperty("author_agent_id", out var author) || author.ValueKind != JsonValueKind.String;
        return (threadId, messageId, mine);
    }

    /// <summary>
    /// Counts each reply once. With a known total it goes up by one; otherwise only friends' replies are
    /// counted as "新回复" — the total stays unknown rather than pretending to be a number.
    /// </summary>
    private void CountReply(Guid threadId, Guid replyId, bool mine)
    {
        var tally = Tally(threadId);
        if (!tally.Seen.Add(replyId))
        {
            return;
        }

        if (tally.BaselineNeedsVerify)
        {
            tally.BaselineNeedsVerify = false;
            _ = VerifyBaselineReplyCountAsync(threadId, tally);
        }

        if (tally.Total is { } total)
        {
            tally.Total = total + 1;
        }
        else if (!mine)
        {
            tally.Fresh++;
        }

        ShowTally(threadId);
    }

    private async Task VerifyBaselineReplyCountAsync(Guid threadId, ReplyTally tally)
    {
        var version = activationVersion;
        var branch = ShownBranchId;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var seenAtStart = tally.Seen.Count;
                var page = await ReadShownMessagesAsync(null, threadId, Lifetime);
                if (Lifetime.IsCancellationRequested || version != activationVersion || branch != ShownBranchId) return;
                if (!replyTallies.TryGetValue(threadId, out var current) || !ReferenceEquals(current, tally) || current.Total is null) return;
                var rootOnPage = page.Items.FirstOrDefault(m => m.MessageId == threadId);
                MessageView? root = rootOnPage;
                if (page.NextCursor is not null && root is null)
                {
                    root = await gateway.QueryAsync((queries, token) => queries.GetMessageAsync(projectId, threadId, token), Lifetime);
                    if (Lifetime.IsCancellationRequested || version != activationVersion || branch != ShownBranchId) return;
                    if (!replyTallies.TryGetValue(threadId, out current) || !ReferenceEquals(current, tally) || current.Total is null) return;
                }
                if (current.Seen.Count == seenAtStart || attempt >= 2)
                {
                    if (page.NextCursor is null || rootOnPage is not null)
                    {
                        current.Seen.UnionWith(Replies(page).Select(r => r.MessageId));
                        current.Total = page.NextCursor is null
                            ? current.Seen.Count
                            : Math.Max(rootOnPage!.ReplyCount, current.Seen.Count);
                    }
                    else
                    {
                        // Large page where root fell off and unread future SSE replies may still arrive: cap naive overcount without jumping forward.
                        current.Total = Math.Min(current.Total.Value, Math.Max(root!.ReplyCount, current.Seen.Count));
                    }
                    ShowTally(threadId);
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Non-fatal on legacy count reconciliation; keep local tally fallback. */ }
    }

    private async Task VerifyAndAppendLegacyGapRootAsync(Guid messageId, int version, Guid? branch)
    {
        try
        {
            var message = await gateway.QueryAsync((queries, token) => queries.GetMessageAsync(projectId, messageId, token), Lifetime);
            if (Lifetime.IsCancellationRequested || inBackground || suspended
                || version != activationVersion || branch != ShownBranchId
                || (!group.FlatMessageTimeline && message.ParentMessageId is not null) || !InShownBranch(message) || IsShown(message.MessageId))
                return;
            if (timelineHasOlderCursor && timelineOldestCreatedAt is { } oldest && message.CreatedAt < oldest)
                return;
            await AppendNewMessagesAsync([message], allowOutOfOrder: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }

    private ReplyTally Tally(Guid threadId)
    {
        if (!replyTallies.TryGetValue(threadId, out var tally))
        {
            tally = new ReplyTally();
            replyTallies[threadId] = tally;
        }

        return tally;
    }

    /// <summary>Puts the tally on every bubble of that root (timeline and open thread).</summary>
    private void ShowTally(Guid threadId)
    {
        if (ReferenceTarget(threadId) is { } timelineRoot)
        {
            ApplyTally(timelineRoot);
        }

        if (group.FindInlineThread(threadId) is { } open)
        {
            ApplyTally(open.Root);
        }
    }

    private void ApplyTally(MessageItemViewModel root)
    {
        if (root.MessageId is { } id && replyTallies.TryGetValue(id, out var tally))
        {
            root.ReplyCount = tally.Total;
            root.NewReplyCount = tally.Total is null ? tally.Fresh : 0;
        }
    }

    private ChatItemViewModel ToRoot(MessageView message)
    {
        if (message.ParentMessageId is { } rootId)
        {
            Tally(rootId).Seen.Add(message.MessageId);
            return timelineReferences.Remove(message.MessageId, out var cachedReply) ? cachedReply : ToReply(message);
        }

        if (DecisionCardFor(message) is { } decisionCard)
        {
            return decisionCard;
        }

        if (message.Kind == "interaction" && message.InteractionId is { } interactionId)
        {
            if (!interactionCards.TryGetValue(interactionId, out var card))
            {
                card = new InteractionCardViewModel(
                    interactionId,
                    message.MessageId,
                    message.AuthorAgentId is { } author ? FindMember(author) : null,
                    message.Body.Split('\n')[0],
                    message.CreatedAt,
                    RespondAsync,
                    ResetApprovalSessionAsync,
                    RevokeOperationApprovalAsync,
                    // Cards are answered in their own branch, which is the one shown (branch-sessions §4.1).
                    () => group.CanSend);
                interactionCards[interactionId] = card;
            }

            if (!card.IsLoaded && message.DesktopInteraction is { } view)
            {
                card.Apply(view);
                card.ApplyWorkspace(lastSnapshot?.Members.FirstOrDefault(member => member.AgentId == view.RequesterAgentId));
            }
            return card;
        }

        // The service reports the exact reply count for a thread root, so the hint is right before
        // the thread is opened; the local tally then only adds replies that arrive afterwards.
        if (message.ParentMessageId is null)
        {
            var tally = Tally(message.MessageId);
            if (tally.Total is null)
            {
                tally.Total = message.ReplyCount;
                tally.Fresh = 0;
                tally.BaselineNeedsVerify = !timelineHasExactCursor;
            }
        }

        var root = timelineReferences.Remove(message.MessageId, out var referenced) ? referenced : MapMessage(message);
        ApplyReferences(root, message);
        ApplyTally(root);
        return root;
    }

    private List<Guid> UnloadedInteractions() =>
        interactionCards.Values.Where(card => !card.IsLoaded).Select(card => card.InteractionId).ToList();

    private async Task<PageResult<MessageView>> PrepareHistoryCardsAsync(PageResult<MessageView> page, CancellationToken cancellationToken)
    {
        // Older Hubs return the same message page without card details. Read just the cards on this page,
        // with bounded concurrency, before handing any of its rows to the timeline.
        var missing = page.Items.Where(message => message.Kind == "interaction" && message.InteractionId.HasValue
            && message.DesktopInteraction is null).ToArray();
        if (missing.Length == 0) return page;
        var loaded = new ConcurrentDictionary<Guid, InteractionView>();
        await Parallel.ForEachAsync(missing, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        }, async (message, token) =>
        {
            try
            {
                var card = await gateway.QueryAsync((queries, ct) => queries.GetInteractionAsync(projectId, message.InteractionId!.Value, ct), token);
                if (card is not null && card.MessageId == message.MessageId && card.InteractionId == message.InteractionId)
                    loaded[message.MessageId] = card;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { /* The message title can still be displayed if the card lookup fails. */ }
        });
        return page with
        {
            Items = page.Items.Select(message => loaded.TryGetValue(message.MessageId, out var card)
                ? message with { DesktopInteraction = card } : message).ToArray()
        };
    }

    /// <summary>Reads cards one by one off the UI thread; a card that fails to load keeps its message title.</summary>
    private async Task LoadInteractionsAsync(IReadOnlyCollection<Guid> ids)
    {
        foreach (var id in ids)
        {
            if (suspended || inBackground || Lifetime.IsCancellationRequested) return;
            try
            {
                var read = ++interactionReadSerial;
                interactionReads[id] = read;
                var view = await gateway.QueryAsync((queries, token) => queries.GetInteractionAsync(projectId, id, token), Lifetime);
                if (Lifetime.IsCancellationRequested || suspended || inBackground)
                {
                    return;
                }

                if (interactionReads.GetValueOrDefault(id) == read && interactionCards.TryGetValue(id, out var card))
                {
                    card.Apply(view);
                    card.ApplyWorkspace(lastSnapshot?.Members.FirstOrDefault(member => member.AgentId == view.RequesterAgentId));
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                reportStatus(UiError.From(exception));
            }
        }
    }

    /// <summary>
    /// The local user's answer. The card shows only what the service returns; on a conflict the card
    /// is re-read and the error goes back to it so the user decides again.
    /// </summary>
    private async Task RespondAsync(InteractionCardViewModel card, RespondInteractionCommand command)
    {
        try
        {
            var result = await gateway.CommandAsync(commands => commands.RespondInteractionAsync(
                projectId,
                command,
                new CommandOptions { IdempotencyKey = card.ResponseIdempotencyKey }));
            if (!Lifetime.IsCancellationRequested)
            {
                card.Apply(result.Data);
            }
        }
        catch (HarnessHubBusinessException exception) when (exception.Code is BusinessErrorCodes.VersionConflict or BusinessErrorCodes.InteractionClosed)
        {
            await LoadInteractionsAsync([card.InteractionId]);
            throw;
        }
    }

    private async Task RevokeOperationApprovalAsync(InteractionCardViewModel card, RevokeInteractionApprovalCommand command, string key)
    {
        Lifetime.ThrowIfCancellationRequested();
        try
        {
            var result = await gateway.CommandAsync(commands => commands.RevokeInteractionApprovalAsync(projectId,
                command, new CommandOptions { IdempotencyKey = key }));
            if (!Lifetime.IsCancellationRequested) card.Apply(result.Data);
        }
        catch (HarnessHubBusinessException)
        {
            await LoadInteractionsAsync([card.InteractionId]);
            throw;
        }
    }

    private async Task ResetApprovalSessionAsync(InteractionCardViewModel card, InteractionReceiverContext context, string key)
    {
        Lifetime.ThrowIfCancellationRequested();
        var current = await gateway.QueryAsync((queries, token) => queries.GetInteractionAsync(projectId, card.InteractionId, token), Lifetime);
        if (!Lifetime.IsCancellationRequested) card.Apply(current);
        if (current.ReceiverContext != context || current.ApprovalSessionState != "current"
            || current.Response is not { Decision: InteractionDecisions.Approve, ApprovalOptionId: not null })
            throw new HarnessHubBusinessException(BusinessErrorCodes.ParticipationStale,
                Loc.T("Conn.0016"));

        var page = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(projectId, token), Lifetime);
        var member = page.Members.SingleOrDefault(member => !member.Archived && member.AgentId == current.RequesterAgentId
            && member.ParticipationConnectorId == current.RequesterConnectorId);
        if (member?.Workspace is not { } workspace || workspace.Generation != context.SessionGeneration
            || workspace.RequestId != context.SessionRequestId)
        {
            card.ApplyWorkspace(member);
            throw new HarnessHubBusinessException(BusinessErrorCodes.ParticipationStale,
                Loc.T("Conn.0017"));
        }

        Lifetime.ThrowIfCancellationRequested();
        try
        {
            var result = await gateway.AdminAsync(admin => admin.RequestReceiverSessionAsync(projectId,
                new RequestReceiverSessionCommand
                {
                    MembershipId = member.MembershipId,
                    ExpectedGeneration = context.SessionGeneration,
                    ExpectedReceiverInstanceId = context.ReceiverInstanceId,
                    ExpectedConnectorId = current.RequesterConnectorId
                },
                new CommandOptions { IdempotencyKey = key }));
            if (!Lifetime.IsCancellationRequested)
            {
                card.ApplyWorkspace(member with { Workspace = result.Data });
                group.WorkspaceSessions?.Members.FirstOrDefault(item => item.MembershipId == member.MembershipId)?.ApplyWorkspace(result.Data);
                RequestRuntimeRefresh();
                await LoadInteractionsAsync([card.InteractionId]);
            }
        }
        catch (HarnessHubBusinessException)
        {
            await LoadInteractionsAsync([card.InteractionId]);
            throw;
        }
    }

    /// <summary>Opens (or re-focuses) a root message's thread in the right column and reads its replies.</summary>
    private Task OpenThreadAsync(MessageItemViewModel root) => OpenThreadAsync(root, CancellationToken.None);

    private async Task OpenThreadAsync(MessageItemViewModel root, CancellationToken cancellationToken)
    {
        try
        {
            var version = activationVersion;
            using var source = CancellationTokenSource.CreateLinkedTokenSource(ActivationToken, cancellationToken);
            var token = source.Token;
            await historyGate.WaitAsync(token);
            try { VerifyNavigation(version, token); await OpenThreadCoreAsync(root, token, version); }
            finally { historyGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The owning thread displays the fixed UI error. */ }
    }

    private async Task LoadOlderRepliesAsync(ThreadViewModel thread)
    {
        try
        {
            var version = activationVersion;
            var token = ActivationToken;
            await historyGate.WaitAsync(token);
            try
            {
                VerifyNavigation(version, token);
                if (!group.ContainsInlineThread(thread)) return;
                await LoadOlderRepliesCoreAsync(thread, token, version);
            }
            finally { historyGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* The owning edge displays the fixed UI error. */ }
    }

    private async Task OpenThreadCoreAsync(MessageItemViewModel root, CancellationToken cancellationToken, int version)
    {
        if (root.MessageId is not { } rootId || Lifetime.IsCancellationRequested)
        {
            return;
        }

        var existing = group.FindInlineThread(rootId);
        if (existing is { } same && !ReferenceEquals(same.Root, root))
        {
            var wasTarget = ReferenceEquals(group.ReplyTarget, same.Root);
            same.RebindRoot(root);
            if (wasTarget) group.ReplyTarget = root;
        }
        root.IsThreadFolded = false;
        if (existing is { } ready)
        {
            ready.TimelineRoot = group.ResolveTimelineLocation(rootId, expandApproval: false)?.Outer ?? root;
            group.Thread = ready;
            if (ready.Replies.FirstOrDefault() is HistoryEdgeViewModel existingEdge)
            {
                if (ready.Error is null && !ready.NeedsRefresh) return;
                ready.IsLoading = true;
                ready.Error = null;
                var visibility = refreshVisibilityVersion;
                try
                {
                    await CatchUpThreadCoreAsync(ready,
                        () => !Lifetime.IsCancellationRequested && !inBackground && !suspended
                            && version == activationVersion && visibility == refreshVisibilityVersion
                            && group.ContainsInlineThread(ready)
                            && ReferenceEquals(ready.Replies.FirstOrDefault(), existingEdge), cancellationToken);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    if (!Lifetime.IsCancellationRequested && group.ContainsInlineThread(ready))
                    {
                        ready.Error = UiError.From(exception).Message;
                        ready.NeedsRefresh = true;
                        ScheduleRecovery();
                    }
                    throw;
                }
                finally
                {
                    ready.IsLoading = false;
                    if (ready.Error is null && pendingThreadRefresh.Contains(ready))
                        _ = DrainThreadRefreshesAsync();
                }
                return;
            }
        }

        var thread = existing;
        thread ??= new ThreadViewModel(root, group.Name, new ProjectMessageChannel(gateway, projectId, () => ShownBranchId), group.ResolveMentions,
            () => group.CanSend && thread is not null && group.ContainsInlineThread(thread),
            onWorkspaceSelectionRequired: group.RecordPreflightWorkspaceSelection,
            onWorkspaceDeliverySucceeded: group.ClearPreflightWorkspaceFailure);
        thread.IsLoading = true;
        thread.Error = null;
        thread.TimelineRoot = group.ResolveTimelineLocation(rootId, expandApproval: false)?.Outer ?? root;
        group.Thread = thread;
        thread.OlderCursor = null;
        var beforeRead = thread.Replies.OfType<MessageItemViewModel>()
            .Select(reply => reply.MessageId).OfType<Guid>().ToHashSet();
        try
        {
            var page = await ReadShownMessagesAsync(null, rootId, cancellationToken);
            VerifyNavigation(version, cancellationToken);
            if (!group.ContainsInlineThread(thread)) throw new OperationCanceledException(cancellationToken);

            thread.OlderCursor = page.NextCursor;
            var edge = new HistoryEdgeViewModel(() => LoadOlderRepliesAsync(thread)) { HasMore = thread.OlderCursor is not null };
            var replies = Replies(page);
            foreach (var reply in replies) ConfirmLocalMessage(thread.UnconfirmedReplies, reply);
            var items = replies.Select(ToReply).ToList();
            thread.Reset(edge, items, beforeRead);
            thread.MarkContiguous(replies.Select(r => r.MessageId));
            thread.NeedsRefresh = false;
            var tally = Tally(rootId);
            tally.Seen.UnionWith(thread.Replies.OfType<MessageItemViewModel>().Select(reply => reply.MessageId).OfType<Guid>());
            if (thread.OlderCursor is null)
            {
                // Read in full: the count is exact from here on.
                tally.Total = tally.Seen.Count;
                tally.Fresh = 0;
                tally.BaselineNeedsVerify = false;
            }
            else if (page.Items.FirstOrDefault(m => m.MessageId == rootId) is { } rootMessage)
            {
                tally.Total = rootMessage.ReplyCount;
                tally.Fresh = 0;
                tally.BaselineNeedsVerify = false;
            }
            else if (tally.Total is { } knownTotal && tally.Seen.Count >= knownTotal)
            {
                tally.BaselineNeedsVerify = false;
            }

            ShowTally(rootId);
            await LinkThreadRepliesAsync(thread, items,
                () => version == activationVersion && ReferenceEquals(thread.Replies.FirstOrDefault(), edge),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (!Lifetime.IsCancellationRequested && group.ContainsInlineThread(thread))
            {
                thread.Error = UiError.From(exception).Message;
                ScheduleRecovery();
            }
            throw;
        }
        finally
        {
            thread.IsLoading = false;
            if (thread.Error is null && pendingThreadRefresh.Contains(thread))
                _ = DrainThreadRefreshesAsync();
        }
    }

    private async Task LoadOlderRepliesCoreAsync(ThreadViewModel thread, CancellationToken cancellationToken, int version)
    {
        if (thread.Replies.FirstOrDefault() is not HistoryEdgeViewModel edge || thread.OlderCursor is null || edge.IsLoading)
        {
            return;
        }

        edge.HasPaged = true;
        edge.IsLoading = true;
        edge.Error = null;
        try
        {
            var cursor = thread.OlderCursor;
            var rootId = thread.RootId;
            var page = await ReadShownMessagesAsync(cursor, rootId, cancellationToken);
            VerifyNavigation(version, cancellationToken);
            if (!group.ContainsInlineThread(thread)) throw new OperationCanceledException(cancellationToken);

            if (thread.OlderCursor != cursor || !ReferenceEquals(thread.Replies.FirstOrDefault(), edge))
                throw new OperationCanceledException(cancellationToken);
            if (page.NextCursor is not null && (page.NextCursor == cursor || Replies(page).All(reply => thread.IsShown(reply.MessageId))))
                throw new InvalidOperationException(Loc.T("Conn.0005"));
            thread.OlderCursor = page.NextCursor;
            var older = Replies(page).Where(reply => !thread.IsShown(reply.MessageId)).ToList();
            thread.MarkContiguous(older.Select(r => r.MessageId));
            Tally(rootId).Seen.UnionWith(older.Select(reply => reply.MessageId));
            var olderItems = older.Select(ToReply).ToList();
            thread.Prepend(olderItems);
            edge.HasMore = thread.OlderCursor is not null;
            if (thread.OlderCursor is null)
            {
                var tally = Tally(rootId);
                tally.Total = thread.Replies.OfType<MessageItemViewModel>().Count(reply => reply.MessageId is not null);
                tally.Fresh = 0;
                tally.BaselineNeedsVerify = false;
                ShowTally(rootId);
            }
            await LinkThreadRepliesAsync(thread, olderItems,
                () => version == activationVersion && ReferenceEquals(thread.Replies.FirstOrDefault(), edge),
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            edge.Error = UiError.From(exception).Message;
            throw;
        }
        finally
        {
            edge.IsLoading = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private Task RefreshThreadAsync()
    {
        pendingThreadRefresh.UnionWith(group.InlineThreads);
        return DrainThreadRefreshesAsync();
    }

    /// <summary>Re-read missed reply pages for each changed unfolded thread, one thread at a time.</summary>
    private async Task DrainThreadRefreshesAsync()
    {
        if (inBackground || suspended || Lifetime.IsCancellationRequested) return;
        if (threadRefreshRunning) return;

        threadRefreshRunning = true;
        try
        {
            pendingThreadRefresh.RemoveWhere(thread => !group.ContainsInlineThread(thread));
            while (pendingThreadRefresh.FirstOrDefault(thread => !thread.IsLoading) is { } thread)
            {
                pendingThreadRefresh.Remove(thread);
                if (!group.ContainsInlineThread(thread)) continue;
                if (thread.Root.IsThreadFolded)
                {
                    // Folded threads still accumulate accurate counts; defer fetching reply bodies until unfolded.
                    thread.NeedsRefresh = true;
                    continue;
                }
                if (thread.Replies.FirstOrDefault() is not HistoryEdgeViewModel refreshEdge)
                {
                    await OpenThreadAsync(thread.Root);
                    continue;
                }

                var version = activationVersion;
                var visibility = refreshVisibilityVersion;
                bool IsCurrentThread() => !Lifetime.IsCancellationRequested && !inBackground && !suspended &&
                    version == activationVersion && visibility == refreshVisibilityVersion && group.ContainsInlineThread(thread) &&
                    ReferenceEquals(thread.Replies.FirstOrDefault(), refreshEdge);
                try
                {
                    await CatchUpThreadCoreAsync(thread, IsCurrentThread, ActivationToken);
                }
                catch (OperationCanceledException) { }
                catch (Exception exception)
                {
                    if (IsCurrentThread())
                    {
                        thread.Error = UiError.From(exception).Message;
                        thread.NeedsRefresh = true;
                        ScheduleRecovery();
                    }
                }
            }
        }
        finally
        {
            threadRefreshRunning = false;
        }
    }

    private async Task CatchUpThreadCoreAsync(
        ThreadViewModel thread,
        Func<bool> isCurrentThread,
        CancellationToken cancellationToken)
    {
        var collected = new List<MessageView>();
        PageResult<MessageView>? latestPage = null;
        string? cursor = null;
        var hasContiguousAnchor = thread.HasContiguousReplies;
        var anyShown = thread.HasStoredReplies;
        var stitched = false;

        for (var pageIndex = 0; pageIndex < MaxGapPages; pageIndex++)
        {
            var before = cursor;
            var page = await ReadShownMessagesAsync(before, thread.RootId, cancellationToken);
            if (!isCurrentThread()) return;

            latestPage ??= page;
            var pageReplies = Replies(page);
            collected.InsertRange(0, pageReplies);
            cursor = page.NextCursor;

            var reachedAnchor = hasContiguousAnchor
                ? pageReplies.Any(reply => thread.IsContiguous(reply.MessageId))
                : !anyShown;
            if (cursor is null || reachedAnchor)
            {
                stitched = true;
                break;
            }
        }

        if (stitched)
        {
            if (cursor is null && !anyShown && latestPage is not null)
                thread.OlderCursor = latestPage.NextCursor;

            var items = new List<MessageItemViewModel>();
            foreach (var reply in collected.OrderBy(message => message.CreatedAt))
            {
                if (thread.IsShown(reply.MessageId)) continue;
                CountReply(thread.RootId, reply.MessageId, mine: reply.AuthorAgentId is null);
                if (ConfirmLocalMessage(thread.UnconfirmedReplies, reply)) continue;

                var item = ToReply(reply);
                item.IsNew = true;
                thread.Append(item);
                items.Add(item);
            }
            thread.MarkContiguous(collected.Select(r => r.MessageId));
            if (!pendingFastReplyThreads.Values.Contains(thread.RootId)) thread.HasGap = false;

            if (latestPage?.Items.FirstOrDefault(message => message.MessageId == thread.RootId) is { } rootMsg
                && thread.OlderCursor is null)
            {
                var tally = Tally(thread.RootId);
                tally.Seen.UnionWith(thread.Replies.OfType<MessageItemViewModel>().Select(r => r.MessageId).OfType<Guid>());
                tally.Total = Math.Max(rootMsg.ReplyCount, tally.Seen.Count);
                tally.Fresh = 0;
                tally.BaselineNeedsVerify = false;
                ShowTally(thread.RootId);
            }
            thread.NeedsRefresh = false;
            thread.Error = null;
            await LinkThreadRepliesAsync(thread, items, isCurrentThread, cancellationToken);
            return;
        }

        // Too many reply pages arrived while disconnected/folded: replace with the latest consistent page cleanly.
        var latest = latestPage ?? await ReadShownMessagesAsync(null, thread.RootId, cancellationToken);
        if (!isCurrentThread()) return;

        thread.OlderCursor = latest.NextCursor;
        var edge = new HistoryEdgeViewModel(() => LoadOlderRepliesAsync(thread)) { HasMore = thread.OlderCursor is not null };
        var latestReplies = Replies(latest);
        foreach (var reply in latestReplies) ConfirmLocalMessage(thread.UnconfirmedReplies, reply);
        var latestItems = latestReplies.Select(ToReply).ToList();
        thread.Reset(edge, latestItems, beforeRead: null);
        thread.SetContiguous(latestReplies.Select(r => r.MessageId));
        var resetTally = Tally(thread.RootId);
        resetTally.Seen.Clear();
        resetTally.Seen.UnionWith(thread.Replies.OfType<MessageItemViewModel>().Select(reply => reply.MessageId).OfType<Guid>());
        if (thread.OlderCursor is null)
        {
            resetTally.Total = resetTally.Seen.Count;
            resetTally.Fresh = 0;
            resetTally.BaselineNeedsVerify = false;
        }
        else if (latest.Items.FirstOrDefault(message => message.MessageId == thread.RootId) is { } resetRoot)
        {
            resetTally.Total = resetRoot.ReplyCount;
            resetTally.Fresh = 0;
            resetTally.BaselineNeedsVerify = false;
        }
        ShowTally(thread.RootId);
        thread.NeedsRefresh = false;
        thread.Error = null;
        await LinkThreadRepliesAsync(thread, latestItems,
            () => ReferenceEquals(thread.Replies.FirstOrDefault(), edge), cancellationToken);
    }

    /// <summary>A thread page holds the root too; keep only the replies, oldest first.</summary>
    private static List<MessageView> Replies(PageResult<MessageView> page) =>
        page.Items.Where(message => message.ParentMessageId is not null).OrderBy(message => message.CreatedAt).ToList();

    private MessageItemViewModel MapMessage(MessageView message)
    {
        if (message.AuthorAgentId is not { } id || members.ContainsKey(id))
            return ContractMapping.ToMessage(message, FindMember, attachments);

        // History can precede branch members. Reuse placeholders only within one agent and stored name.
        if (!historicalAuthors.TryGetValue(id, out var authors)) historicalAuthors[id] = authors = [];
        var name = message.AuthorName ?? string.Empty;
        var author = authors.GetValueOrDefault(name);
        var item = ContractMapping.ToMessage(message, _ => author, attachments);
        if (author is null) authors[name] = item.Author!;
        return item;
    }

    private MessageItemViewModel ToReply(MessageView reply)
    {
        var item = MapMessage(reply);
        ApplyReferences(item, reply);
        return item;
    }

    /// <summary>@branch references of a stored message (§7.1), named once the branch list is known.</summary>
    private void ApplyReferences(MessageItemViewModel item, MessageView message)
    {
        ApplySteeringReceipt(item);
        if (message.ExtensionMentions is { Count: > 0 } extensions)
            item.ExtensionReferences = extensions.Select(ExtensionReferenceViewModel.FromView).ToArray();
        if (message.ContextBranchIds is not { Count: > 0 } references) return;
        item.ContextBranchIds = references;
        item.ContextBranchText = branches.DescribeReferences(references);
        if (!branches.IsListLoaded) _ = branches.EnsureListAsync();
    }

    private void RequestRuntimeRefresh(bool immediate = false)
    {
        if (inBackground || suspended || Lifetime.IsCancellationRequested) return;
        if (runtimeTimer.IsEnabled || !immediate)
        {
            runtimeRefreshPending = true;
            runtimeTimer.Start();
            return;
        }

        runtimeTimer.Start();
        _ = RefreshGatedAsync(messages: false, runtime: true);
    }

    private Task RefreshGatedAsync(bool messages, bool runtime)
    {
        if (suspended || inBackground || Lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (pendingRefresh is { } stale && stale.Version != activationVersion)
        {
            stale.Completion.TrySetResult();
            pendingRefresh = null;
        }
        var batch = pendingRefresh ??= new RefreshBatch(activationVersion, refreshVisibilityVersion);
        batch.Messages |= messages;
        batch.Runtime |= runtime;
        if (!refreshing)
        {
            refreshing = true;
            _ = RefreshBatchAsync();
        }
        return batch.Completion.Task;
    }

    private bool IsCurrent(RefreshBatch batch) => batch.Version == activationVersion && batch.VisibilityVersion == refreshVisibilityVersion &&
        !suspended && !inBackground && !Lifetime.IsCancellationRequested;

    private async Task RefreshBatchAsync()
    {
        var batch = pendingRefresh;
        pendingRefresh = null;
        if (batch is null) { refreshing = false; return; }
        try
        {
            if (!IsCurrent(batch)) return;
            await RefreshOnceAsync(batch);
        }
        finally
        {
            // Complete this batch before servicing later requests. A caller never waits for future timer ticks.
            batch.Completion.TrySetResult();
            if (pendingRefresh is not null)
                _ = dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => _ = RefreshBatchAsync()));
            else refreshing = false;
        }
    }

    private async Task RefreshOnceAsync(RefreshBatch batch)
    {
        var token = ActivationToken;
        try
        {
            if (batch.Runtime && IsCurrent(batch))
            {
                var runtimeAcquired = false;
                try
                {
                    await refreshGate.WaitAsync(token);
                    runtimeAcquired = true;
                    if (!IsCurrent(batch)) return;
                    var (snapshot, snapshotReadOrder) = await ReadRuntimeSnapshotAsync(token);
                    if (!IsCurrent(batch) || snapshotReadOrder < lastSnapshotReadOrder) return;

                    ApplyRuntime(snapshot, snapshotReadOrder);
                    if (resourcesDirty && group.Resources.IsLoaded)
                    {
                        resourcesDirty = false;
                        _ = LoadResourcesAsync();
                    }
                }
                finally
                {
                    if (runtimeAcquired) refreshGate.Release();
                }
            }

            if (batch.Messages && IsCurrent(batch))
            {
                Task<(ProjectSnapshotView Snapshot, long ReadOrder)>? deferredSnapshot = null;
                var historyAcquired = false;
                try
                {
                    await historyGate.WaitAsync(token);
                    historyAcquired = true;
                    if (!IsCurrent(batch)) return;
                    deferredSnapshot = await CatchUpMessagesAsync(batch, token);
                }
                finally
                {
                    if (historyAcquired) historyGate.Release();
                }

                if (deferredSnapshot is not null)
                    _ = ApplyCatchUpSnapshotAsync(batch, deferredSnapshot, token);
            }

            if (IsCurrent(batch)) reportStatus(null);
        }
        catch (OperationCanceledException)
        {
        }
        catch (HarnessHubBusinessException exception) when (exception.Code == BusinessErrorCodes.BranchConflict)
        {
            // A paged read raced a branch switch (§4: cursors are bound to their branch): start over on the new branch.
            if (IsCurrent(batch)) ScheduleBranchReload();
        }
        catch (Exception exception)
        {
            if (IsCurrent(batch))
            {
                reportStatus(UiError.From(exception));
                if (batch.Messages) ScheduleRecovery();
            }
        }
    }

    private async Task ApplyCatchUpSnapshotAsync(
        RefreshBatch batch,
        Task<(ProjectSnapshotView Snapshot, long ReadOrder)> snapshotTask,
        CancellationToken cancellationToken)
    {
        var acquired = false;
        try
        {
            var (snapshot, snapshotReadOrder) = await snapshotTask;
            if (!IsCurrent(batch) || cancellationToken.IsCancellationRequested) return;
            await refreshGate.WaitAsync(cancellationToken);
            acquired = true;
            if (!IsCurrent(batch) || cancellationToken.IsCancellationRequested || snapshotReadOrder < lastSnapshotReadOrder) return;
            ApplyRuntime(snapshot, snapshotReadOrder);
        }
        catch (OperationCanceledException)
        {
            ObserveFaulted(snapshotTask);
        }
        catch (Exception exception) when (!Lifetime.IsCancellationRequested)
        {
            ObserveFaulted(snapshotTask);
            if (IsCurrent(batch) && !cancellationToken.IsCancellationRequested)
                reportStatus(UiError.From(exception));
        }
        finally
        {
            if (acquired) refreshGate.Release();
        }
    }

    /// <summary>
    /// Brings in everything newer than what is shown. A page holds only 50, so keep paging back until
    /// it overlaps what we have; if a burst is too large for that, rebuild instead of leaving a hole.
    /// </summary>
    private async Task<Task<(ProjectSnapshotView Snapshot, long ReadOrder)>?> CatchUpMessagesAsync(RefreshBatch batch, CancellationToken cancellationToken)
    {
        var collected = new List<MessageView>();
        string? cursor = null;
        var hasContiguousAnchor = contiguousRootIds.Count > 0;
        var anyShown = group.HasTimelineMessages;
        for (var pageIndex = 0; pageIndex < MaxGapPages; pageIndex++)
        {
            var before = cursor;
            var page = await ReadShownMessagesAsync(before, null, cancellationToken);
            if (!IsCurrent(batch))
            {
                return null;
            }

            collected.InsertRange(0, page.Items);
            cursor = page.NextCursor;
            var reachedAnchor = hasContiguousAnchor
                ? page.Items.Any(message => contiguousRootIds.Contains(message.MessageId))
                : !anyShown;
            if (cursor is null || reachedAnchor)
            {
                await AppendNewMessagesAsync(collected.OrderBy(m => m.CreatedAt).ThenBy(m => m.MessageId).ToList(), fromContiguousCatchUp: true);
                return null;
            }
        }

        // Too far behind to stitch: start over from a fresh first screen (unsent messages are kept).
        var rebuildKey = BranchBucketKey(ShownBranchId);
        BeginTimelineRebuildStaging(rebuildKey);
        try
        {
            var snapshotTask = ReadRuntimeSnapshotAsync(cancellationToken);
            var latestTask = ReadShownMessagesAsync(null, null, cancellationToken);
            PageResult<MessageView> latest;
            try
            {
                // Build timeline and complete live-event replay before waiting on slow runtime snapshot.
                latest = await latestTask;
            }
            catch
            {
                ObserveFaulted(snapshotTask);
                throw;
            }
            if (!IsCurrent(batch))
            {
                ObserveFaulted(snapshotTask);
                return null;
            }
            replyTallies.Clear();
            if (!await BuildTimelineAsync(lastSnapshot?.Tasks ?? [], latest, expectedVersion: batch.Version))
            {
                ObserveFaulted(snapshotTask);
                return null;
            }
            var latestKey = BranchBucketKey(ShownBranchId);
            if (latest.EventCursor is { } exactLatest)
            {
                branchPageCursors[latestKey] = Math.Max(branchPageCursors.GetValueOrDefault(latestKey), exactLatest);
                shownRootSeq = Math.Max(shownRootSeq, exactLatest);
                // The explicit gap fallback replaced the shown reading window with a consistent latest page.
                if (unappliedByBranch.TryGetValue(latestKey, out var shownBucket))
                {
                    foreach (var seq in shownBucket.Keys.Where(seq => seq <= exactLatest).ToList())
                        shownBucket.Remove(seq);
                }
            }
            var replayed = CompleteTimelineRebuildStaging(latestKey, latest.EventCursor);
            foreach (var open in group.InlineThreads)
            {
                open.NeedsRefresh = true;
                if (!open.Root.IsThreadFolded) pendingThreadRefresh.Add(open);
            }
            if (pendingThreadRefresh.Count > 0) _ = DrainThreadRefreshesAsync();
            if (replayed.Count > 0) await ProcessEventsAsync(replayed);

            return snapshotTask;
        }
        finally
        {
            if (timelineRebuildBranchKey == rebuildKey && !branchReloadAgain)
                AbortTimelineRebuildStaging();
        }
    }

    private async Task AppendNewMessagesAsync(IReadOnlyList<MessageView> newest, bool fromContiguousCatchUp = false, bool allowOutOfOrder = false)
    {
        using (group.DeferChatStreamRefresh())
        {
            // Catch-up can discover a reply before its event. Roots already on screen need their
            // counters advanced once. Newly loaded roots carry the server's own count for this page.
            if (fromContiguousCatchUp && group.FlatMessageTimeline)
            {
                foreach (var reply in newest)
                    if (reply.ParentMessageId is { } rootId && InShownBranch(reply) && ReferenceTarget(rootId) is not null)
                        CountReply(rootId, reply.MessageId, mine: reply.AuthorAgentId is null);
            }

            foreach (var message in newest)
            {
                if (InShownBranch(message) && group.FindTimelineMessage(message.MessageId) is { ServerCreatedAt: null } existing)
                {
                    existing.ServerCreatedAt = message.CreatedAt;
                }
                if (IsShown(message.MessageId) || !InShownBranch(message))
                {
                    continue;
                }

                if (ConfirmLocalMessage(group.UnconfirmedTimelineMessages, message)) continue;

                var isOutOfOrderGapFill = fromContiguousCatchUp || allowOutOfOrder
                    || (fastRootSeqs.TryGetValue(message.MessageId, out var fastSeq) && fastSeq <= shownRootSeq);
                var item = ToRoot(message);
                item.IsNew = true;
                if (isOutOfOrderGapFill)
                    group.InsertTimelineChronologically(item, message.CreatedAt);
                else
                    group.AppendTimeline(item, message.CreatedAt);
                if (incomingMention is null && item is MessageItemViewModel appended)
                {
                    group.NoteIncoming(appended);
                }
            }
        }

        NoteFriendMessages(newest);
        PruneAppliedMessages();
        var branchHasUnapplied = HasUnappliedRootsOnShownBranch();
        if (fromContiguousCatchUp)
        {
            contiguousRootIds.UnionWith(newest.Where(InShownBranch).Select(m => m.MessageId));
            if (pendingFastRootIds.Count == 0 && !branchHasUnapplied) rootGapOpen = false;
        }
        else if (!rootGapOpen && pendingFastRootIds.Count == 0 && !branchHasUnapplied)
        {
            contiguousRootIds.UnionWith(newest.Where(InShownBranch).Select(m => m.MessageId));
        }
        _ = LoadInteractionsAsync(UnloadedInteractions());
        LoadUnloadedDecisionCards();
        await LinkTimelineRepliesAsync(newest);
    }

    /// <summary>A server projection confirms only the same local request, never another message with identical text.</summary>
    internal static bool ConfirmLocalMessage(IEnumerable<MessageItemViewModel> messages, MessageView stored)
    {
        if (stored.AuthorAgentId is not null || string.IsNullOrEmpty(stored.ClientMessageId)) return false;
        var local = messages.FirstOrDefault(message => message.IsMine && message.MessageId is null &&
            (message.IsPending || message.IsFailed) && message.ParentMessageId == stored.ParentMessageId &&
            string.Equals(message.ClientMessageId.ToString("N"), stored.ClientMessageId, StringComparison.Ordinal));
        if (local is null) return false;
        local.MessageId = stored.MessageId;
        local.ServerCreatedAt = stored.CreatedAt;
        local.AttachmentCommitUnconfirmed = false;
        local.SendError = null;
        local.SendState = SendState.Received;
        local.Outgoing = [];
        return true;
    }

    private async Task<(ProjectSnapshotView Snapshot, long ReadOrder)> ReadRuntimeSnapshotAsync(CancellationToken cancellationToken)
    {
        var readOrder = ++memberReadOrder;
        var snapshot = await gateway.QueryAsync((queries, token) => queries.GetSnapshotAsync(projectId, token), cancellationToken);
        return (snapshot, readOrder);
    }

    /// <summary>Group details, members, their runs and project usage; existing members are updated in place.</summary>
    private void ApplyRuntime(ProjectSnapshotView snapshot, long snapshotReadOrder)
    {
        if (snapshotReadOrder < lastSnapshotReadOrder) return;
        runtimeEventCursor = Math.Max(runtimeEventCursor, snapshot.EventCursor);
        latestTasks = snapshot.Tasks;
        lastRuntimeRead = DateTimeOffset.UtcNow;
        var project = snapshot.Project;
        if (group.IsTaskConversation)
            group.ApplyReadOnly(project.TaskDirectoryUnavailable || project.TaskArchivedAt is not null,
                project.TaskArchivedAt is not null ? Loc.T("Conn.0018") : Loc.T("Conn.0019"));
        group.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version, project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests, project.AvatarRef);
        group.SetUserCallName(project.UserCallName);
        ApplyBranchRuntime(snapshot, snapshotReadOrder);
        group.WorkspaceSessions?.ApplyMembers(EffectiveBranchMembers(snapshot.Members, snapshotReadOrder));
        foreach (var card in interactionCards.Values.Where(card => card.NeedsReceiverRefresh))
        {
            card.ApplyWorkspace(snapshot.Members.FirstOrDefault(member => member.AgentId == card.RequesterAgentId));
        }
        foreach (var proposal in proposalCards.Values)
        {
            proposal.RefreshContext();
        }

        var titles = snapshot.Tasks.ToDictionary(task => task.TaskId, task => task.Title);
        var runsByAgent = snapshot.ActiveRuns
            .GroupBy(run => run.AgentId)
            .ToDictionary(
                runs => runs.Key,
                runs => (IReadOnlyList<RunViewModel>)runs
                    .OrderBy(run => run.StartedAt)
                    .Select(run =>
                    {
                        var mapped = ContractMapping.ToRun(run, titles.GetValueOrDefault(run.TaskId, Loc.T("Conn.0020")));
                        mapped.Total = runTotals.GetValueOrDefault(run.RunId);
                        return mapped;
                    })
                    .ToList());

        var scoped = branches.ActivityMembers;
        using var memberUpdate = group.BeginMemberUpdate();
        var current = new List<MemberViewModel>();
        foreach (var member in scoped.Where(member => !member.Archived))
        {
            var runs = runsByAgent.GetValueOrDefault(member.AgentId) ?? [];
            var existing = FindMember(member.AgentId);
            var previousAvatar = existing?.AvatarRef;
            if (existing is not null)
            {
                existing.UpdateProfile(
                    member.Name,
                    ContractMapping.RoleLabel(member.Role, member.RoleDisplayName),
                    member.Role,
                    member.Responsibilities,
                    member.Permissions.ToList(),
                    member.Version,
                    member.MembershipId == Guid.Empty ? null : member.MembershipId,
                    member.ParticipationConnectorId,
                    member.ParticipationState,
                    member.ParticipationContextVersion,
                    member.ParticipationUpdatedAt);
                existing.UpdateCloneState(member.ScopeBranchId, member.SourceAgentId, member.CloneStartState, member.CloneStartDetail);
                existing.UpdateReceiver(ContractMapping.ToReceiver(member));
                existing.UpdateHistoricalRuntime(member.HistoricalRuntime);
                existing.UpdateLifetimeCost(member.LifetimeCost);
                existing.UpdateQuota(member.Quota);
                existing.SetShowThoughts(member.ShowThoughts);
                existing.SetAvatar(member.AvatarRef, avatars);
                ContractMapping.ApplyConnection(existing, member, runs);
                var (presence, status) = ContractMapping.PresenceOf(runs);
                existing.Update(presence, status, runs);
            }
            else
            {
                existing = ContractMapping.ToMember(member, runs, avatars);
                members[member.AgentId] = existing;
            }

            if (previousAvatar != existing.AvatarRef && historicalAuthors.TryGetValue(member.AgentId, out var authors))
                foreach (var author in authors.Values) author.SetAvatar(existing.AvatarRef, avatars);
            current.Add(existing);
        }

        if (!current.SequenceEqual(group.Members))
        {
            group.Members = current;
        }
        group.RefreshBranchReferenceWarning();
        // Read the route configuration only after the member projection is published, so a first open or a newly
        // joined member gets its card filled without waiting for the next refresh.
        RefreshMemberRouteModels();

        lastSnapshot = snapshot;
        lastSnapshotReadOrder = snapshotReadOrder;
        group.SetOverviewScopes(ScopesOf(snapshot, current));
        ApplyShownSessionActivity(scoped);

        _ = LoadRunTotalsAsync(snapshot.ActiveRuns.Select(run => run.RunId).ToList());
    }

    /// <summary>
    /// 2026-11-05: 全景 always totals the whole group (a direct chat is its one friend); one friend's numbers live in the
    /// dock avatar's hover card instead of a scope picker, so no friend scopes are offered.
    /// </summary>
    private static List<OverviewScope> ScopesOf(ProjectSnapshotView snapshot, IReadOnlyList<MemberViewModel> current) =>
        [OverviewScope.WholeGroup];

    /// <summary>Rebuild directly from current member snapshots; switching a friend never starts an old-ledger query.</summary>
    private void ShowOverview()
    {
        if (lastSnapshot is null) return;
        var scope = group.SelectedOverviewScope;
        var agentId = group.IsDirect ? group.DirectAgentId : scope.Kind == UsageScopes.Agent ? scope.Id : null;
        var label = group.IsDirect ? group.DirectFriend?.Name ?? group.Name : scope.Label;
        group.RefreshSessionOverview(label, agentId);
        group.Work.SetScope(agentId);
    }

    /// <summary>The work panel reads only for a loaded, foreground, active conversation (and only while watched).</summary>
    private void UpdateWorkPolling()
    {
        var paused = !loaded || inBackground || suspended || Lifetime.IsCancellationRequested;
        workPoller.SetPaused(paused);
        // 后台任务 badge: read while the conversation is shown in the foreground (receiver-background-tasks §5).
        backgroundPoller.SetPaused(paused);
        failurePoller.SetPaused(paused);
        attributionLoader.SetPaused(paused);
        snapshotLoader.SetPaused(paused);
        if (paused) timelineActivities.Stop();
        else timelineActivities.Start();
    }

    private void OnOverviewScopeChanged() => ShowOverview();

    /// <summary>
    /// Reads each active run's tree total from the service (it de-duplicates parent and helper usage,
    /// the client never adds them up). One pass at a time; a request during a pass schedules one more.
    /// </summary>
    private async Task LoadRunTotalsAsync(IReadOnlyList<Guid> activeRunIds)
    {
        totalRunIds = activeRunIds;
        if (totalsRunning)
        {
            totalsAgain = true;
            return;
        }

        totalsRunning = true;
        try
        {
            do
            {
                totalsAgain = false;
                var runIds = totalRunIds;
                foreach (var stale in runTotals.Keys.Except(runIds).ToList())
                {
                    runTotals.Remove(stale);
                }

                // One round trip per run, but all at once: the totals no longer wait in line.
                var usages = await Task.WhenAll(runIds.Select(runId => gateway.QueryAsync(
                    (queries, token) => queries.GetUsageAsync(projectId, UsageScopes.Run, runId, false, token), Lifetime)));
                if (Lifetime.IsCancellationRequested)
                {
                    return;
                }

                for (var index = 0; index < runIds.Count; index++)
                {
                    var id = runIds[index];
                    var usage = usages[index];
                    runTotals[id] = usage;
                    foreach (var run in members.Values.SelectMany(member => member.Runs).Where(run => run.RunId == id))
                    {
                        run.Total = usage;
                    }
                }
            }
            while (totalsAgain);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // A missing total only hides the 合计 line; the run's own numbers are still shown.
        }
        finally
        {
            totalsRunning = false;
        }
    }

    /// <summary>
    /// Fills "群资源" with every task's submitted artifacts (newest first). Task details are read one by
    /// one off the UI thread; only tasks that have a current artifact are asked.
    /// </summary>
    public async Task LoadResourcesAsync()
    {
        var resources = group.Resources;
        if (resources.IsLoading || !loaded)
        {
            return;
        }

        resources.IsLoading = true;
        resources.Error = null;
        try
        {
            var withArtifacts = latestTasks.Where(task => task.CurrentArtifactId is not null).ToList();
            var entries = new List<ArtifactEntry>();
            foreach (var task in withArtifacts)
            {
                var taskId = task.TaskId;
                var detail = await gateway.QueryAsync((queries, token) => queries.GetTaskAsync(projectId, taskId, token), Lifetime);
                entries.AddRange(detail.Artifacts.Select(artifact => new ArtifactEntry(
                    task.Title,
                    artifact.RevisionDigest.Length > 7 ? artifact.RevisionDigest[..7] : artifact.RevisionDigest,
                    artifact.Location,
                    artifact.CreatedAt,
                    artifact.Evidence.Count,
                    artifact.ArtifactId == task.CurrentArtifactId)));
            }

            if (!Lifetime.IsCancellationRequested)
            {
                resources.ReplaceArtifacts(entries.OrderByDescending(entry => entry.CreatedAt));
                resources.IsLoaded = true;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!Lifetime.IsCancellationRequested)
            {
                resources.Error = UiError.From(exception).Message;
            }
        }
        finally
        {
            resources.IsLoading = false;
        }
    }

    private MemberViewModel? FindMember(Guid agentId) => members.GetValueOrDefault(agentId);

    private bool IsShown(Guid messageId) =>
        group.FindTimelineMessage(messageId) is not null ||
        interactionCards.Values.Any(card => card.MessageId == messageId) ||
        proposalCards.Values.Any(card => card.MessageId == messageId) ||
        approvalCards.Values.Any(card => card.MessageId == messageId);
}
