using System.Text.Json;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Events;
using HarnessHub.Contracts.Queries;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Data;

/// <summary>
/// Follows a group that is not open: friends' new messages raise its unread count and refresh the
/// group list's latest line, and a rename made elsewhere shows up. It starts where the user stopped
/// reading (the closed connection's cursor) or, for a group not opened yet, at the current end of the
/// stream. Problems stay quiet here; the open group's connection is what reports service trouble.
/// </summary>
public sealed class GroupWatcher : IDisposable
{
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly ServiceGateway gateway;
    private readonly GroupViewModel group;
    private readonly Guid projectId;
    private readonly Dispatcher dispatcher;
    private readonly IReadOnlySet<Guid> alreadyRead;
    private readonly AvatarStore? avatars;
    private readonly Action<GroupViewModel, ProjectEventView, long>? incomingMention;
    private readonly CancellationTokenSource lifetime = new();
    private int previewScheduled;
    private int membersScheduled;
    private long cursor;
    private long attentionAfter;

    public GroupWatcher(ServiceGateway gateway, GroupViewModel group, Dispatcher dispatcher, IReadOnlySet<Guid>? alreadyRead = null,
        AvatarStore? avatars = null, Action<GroupViewModel, ProjectEventView, long>? incomingMention = null)
    {
        this.gateway = gateway;
        this.group = group;
        this.avatars = avatars;
        this.incomingMention = incomingMention;
        projectId = group.ProjectId ?? throw new ArgumentException("Only service-backed groups can be watched.", nameof(group));
        this.dispatcher = dispatcher;
        this.alreadyRead = alreadyRead ?? new HashSet<Guid>();
    }

    private CancellationToken Lifetime => lifetime.Token;

    /// <summary>Last project-event sequence this watcher has handled; the shell records it when the conversation is opened.</summary>
    public long Cursor => Volatile.Read(ref cursor);

    /// <summary>The last event covered by the live attention baseline, even if unread replay started earlier.</summary>
    internal long? AttentionCursor => Volatile.Read(ref attentionAfter) is var baseline && baseline != long.MaxValue
        ? Math.Max(Cursor, baseline) : null;

    /// <param name="after">Last event the user has seen; null reads the current end from a snapshot.</param>
    public void Start(long? after)
    {
        // A replay for unread badges is not a new message notification. When starting without a live cursor,
        // the initial snapshot supplies the attention baseline separately from the persisted unread position.
        attentionAfter = after ?? long.MaxValue;
        // Opening a conversation clears its badge and records ReadThroughSeq. A watcher resumed from an older
        // ProjectConnection.SeenCursor must not count those already-read events again (2026-11-08).
        var from = after is { } value ? group.BranchReadThrough.Count > 0
            ? Math.Min(value, group.BranchReplayCursor) : Math.Max(value, group.ReadThroughSeq) : (long?)null;
        _ = Task.Run(() => RunAsync(from, Lifetime));
    }

    public void Dispose() => lifetime.Cancel();

    private async Task RunAsync(long? after, CancellationToken cancellationToken)
    {
        while (after is null)
        {
            try
            {
                var snapshot = await gateway.QueryAsync((queries, token) => queries.GetSnapshotAsync(projectId, token), cancellationToken);
                // A read position saved on this computer (UiStateStore) resumes counting from there, so friends' messages
                // that arrived while the client was closed still raise the badge; never past the current end.
                var readThrough = group.BranchReplayCursor;
                after = readThrough > 0 && readThrough < snapshot.EventCursor ? readThrough : snapshot.EventCursor;
                attentionAfter = snapshot.EventCursor;
                var project = snapshot.Project;
                Post(() =>
                {
                    group.InitializeBranchReadBaseline(snapshot.EventCursor);
                    group.ApplyDetails(project.Name, project.Repository, project.DefaultBranch, project.Version,
                        project.ExecutionApproval, project.ReviewPolicy, project.NotifyUnmentionedMembers, project.AllowHarnessAcceptanceRequests,
                        project.AvatarRef);
                    group.SetIdleCloseMinutes(project.IdleCloseMinutes);
                    group.SetUserCallName(project.UserCallName);
                    // The default group avatar composes these friends; fill it before the group is ever opened.
                    group.SetAvatarMembers(snapshot.Members.Where(member => !member.Archived && MemberVisibility.IsOrdinary(member))
                        .Select(member => ContractMapping.ToMember(member, [], avatars)).ToArray());
                });
                if (snapshot.RecentMessages.MaxBy(message => message.CreatedAt) is { } latest)
                {
                    Post(() => ShowLatest(latest));
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (!IsGone(exception))
            {
                if (!await DelayAsync(cancellationToken))
                {
                    return;
                }
            }
            catch
            {
                return;
            }
        }

        Volatile.Write(ref cursor, after.Value);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var streamGeneration = gateway.Generation;
                await foreach (var projectEvent in gateway.Events.ReadAsync(projectId, Cursor, cancellationToken))
                {
                    Handle(projectEvent, streamGeneration);
                    Volatile.Write(ref cursor, projectEvent.Seq);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (!IsGone(exception))
            {
                if (!await DelayAsync(cancellationToken))
                {
                    return;
                }
            }
            catch
            {
                // The group is gone or no longer visible to us; nothing left to follow.
                return;
            }
        }
    }

    private void Handle(ProjectEventView projectEvent, long streamGeneration)
    {
        // The user opened this conversation through an event that was already counted (or a replay started before it):
        // never raise the badge again for anything at or before that point.
        switch (projectEvent.Type)
        {
            case "conversation.branch_deleted":
                Post(() => group.ForgetBranchUnread(projectEvent.EntityId));
                break;
            case "message.created":
                // Only friends' lines count as unread; the user's own sends come from this desktop.
                if (!projectEvent.Payload.TryGetProperty("retry_of_event_id", out _) && !alreadyRead.Contains(projectEvent.EntityId) &&
                    projectEvent.Payload.TryGetProperty("author_agent_id", out var author) && author.ValueKind == JsonValueKind.String)
                {
                    if (projectEvent.Seq > attentionAfter) incomingMention?.Invoke(group, projectEvent, streamGeneration);
                    var branchId = projectEvent.Payload.TryGetProperty("branch_id", out var branch) && branch.ValueKind == JsonValueKind.String
                        && branch.TryGetGuid(out var id) ? id : (Guid?)null;
                    Post(() =>
                    {
                        if (branchId is { } messageBranch) group.NoteBranchMessage(messageBranch, projectEvent.Seq);
                        else group.NoteUnbranchedMessage(projectEvent.Seq);
                    });
                }

                SchedulePreview();
                break;
            case "project.member_added":
            case "project.member_removed":
                // Joining, leaving or archiving changes the default avatar even while the group is closed.
                ScheduleAvatarMembers();
                break;
            case "project.updated":
                var payload = projectEvent.Payload;
                if (payload.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    && payload.TryGetProperty("version", out var version) && version.TryGetInt32(out var number))
                {
                    var repository = Text(payload, "repository");
                    var branch = Text(payload, "default_branch");
                    var newName = name.GetString()!;
                    var approval = Text(payload, "execution_approval");
                    var review = Text(payload, "review_policy");
                    bool? notifyUnmentioned = payload.TryGetProperty("notify_unmentioned_members", out var notify)
                        && notify.ValueKind is JsonValueKind.True or JsonValueKind.False ? notify.GetBoolean() : null;
                    bool? allowAcceptance = payload.TryGetProperty("allow_harness_acceptance_requests", out var acceptance)
                        && acceptance.ValueKind is JsonValueKind.True or JsonValueKind.False ? acceptance.GetBoolean() : null;
                    Post(() =>
                    {
                        group.ApplyDetails(newName, repository, branch, number, approval, review, notifyUnmentioned, allowAcceptance,
                            Text(payload, "avatar_ref"));
                        if (payload.TryGetProperty("idle_close_minutes", out var idle) && idle.TryGetInt32(out var minutes))
                            group.SetIdleCloseMinutes(minutes);
                    });
                }

                break;
        }
    }

    /// <summary>A member change refreshes the friends the default avatar is composed from.</summary>
    private void ScheduleAvatarMembers()
    {
        if (Interlocked.Exchange(ref membersScheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(CoalesceDelay, Lifetime);
                Interlocked.Exchange(ref membersScheduled, 0);
                var page = await gateway.QueryAsync((queries, token) => queries.GetMembersAsync(projectId, token), Lifetime);
                Post(() => group.SetAvatarMembers(page.Members.Where(member => !member.Archived && MemberVisibility.IsOrdinary(member))
                    .Select(member => ContractMapping.ToMember(member, [], avatars)).ToArray()));
            }
            catch
            {
                // The next member event or reconnect fills it in; the previous montage stays.
                Interlocked.Exchange(ref membersScheduled, 0);
            }
        });
    }

    /// <summary>A burst of messages becomes one read of the latest page.</summary>
    private void SchedulePreview()
    {
        if (Interlocked.Exchange(ref previewScheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(CoalesceDelay, Lifetime);
                Interlocked.Exchange(ref previewScheduled, 0);
                var page = await gateway.QueryAsync((queries, token) => gateway.SupportsFlatMessageTimeline
                    ? queries.GetTimelineMessagesAsync(projectId, null, null, token)
                    : queries.GetMessagesAsync(projectId, null, null, token), Lifetime);
                if (page.Items.MaxBy(message => message.CreatedAt) is { } latest)
                {
                    Post(() => ShowLatest(latest));
                }
            }
            catch
            {
                // A missed preview is harmless: the next message or opening the group brings it.
                Interlocked.Exchange(ref previewScheduled, 0);
            }
        });
    }

    private void ShowLatest(MessageView message) =>
        group.ShowLatest(message.AuthorAgentId is null ? Loc.T("Shell.0003") : message.AuthorName ?? Loc.T("Ui.0046"), message.Body, message.CreatedAt);

    private void Post(Action action) => _ = dispatcher.InvokeAsync(() =>
    {
        if (!Lifetime.IsCancellationRequested)
        {
            action();
        }
    });

    private async Task<bool> DelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(RetryDelay, cancellationToken);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsGone(Exception exception) =>
        exception is HarnessHubBusinessException { Code: BusinessErrorCodes.NotFound or BusinessErrorCodes.Forbidden };

    private static string? Text(JsonElement payload, string property) =>
        payload.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
