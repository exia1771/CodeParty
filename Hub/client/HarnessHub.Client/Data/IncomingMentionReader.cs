using System.Text.Json;
using System.Windows.Threading;
using HarnessHub.Client.ViewModels;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Events;

namespace HarnessHub.Client.Data;

/// <summary>
/// Message events contain references, not message bodies. Read the exact new friend message, independently of
/// timeline paging, so a closed/background conversation or a reply can still notify the user. One shell-owned
/// queue survives watcher/live-connection handoff and coalesces duplicate delivery across branch windows.
/// </summary>
internal sealed class IncomingMentionReader(ServiceGateway gateway, Dispatcher dispatcher,
    Func<GroupViewModel, bool> isTracked) : IDisposable
{
    private const int RememberedCapacity = 1024;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Queue<Pending> pending = new();
    private readonly HashSet<(long Generation, Guid MessageId)> seen = [];
    private readonly Queue<(long Generation, Guid MessageId)> seenOrder = new();
    private bool draining;

    public void Enqueue(GroupViewModel group, ProjectEventView projectEvent, long generation)
    {
        if (projectEvent.Type != "message.created" || projectEvent.Payload.ValueKind != JsonValueKind.Object
            || projectEvent.Payload.TryGetProperty("retry_of_event_id", out var retry) && retry.ValueKind == JsonValueKind.String
            || !projectEvent.Payload.TryGetProperty("author_agent_id", out var author) || author.ValueKind != JsonValueKind.String
            || !author.TryGetGuid(out var authorId)) return;

        var source = group.BranchViewSource ?? group;
        if (dispatcher.HasShutdownStarted || lifetime.IsCancellationRequested) return;
        if (!dispatcher.CheckAccess())
        {
            _ = dispatcher.InvokeAsync(() => AddPending(source, projectEvent.EntityId, authorId, generation));
            return;
        }
        AddPending(source, projectEvent.EntityId, authorId, generation);
    }

    private void AddPending(GroupViewModel group, Guid messageId, Guid authorId, long generation)
    {
        if (!IsCurrent(group, generation) || group.ProjectId is not { } projectId) return;
        var key = (generation, messageId);
        if (!seen.Add(key)) return;
        seenOrder.Enqueue(key);
        while (seenOrder.Count > RememberedCapacity) seen.Remove(seenOrder.Dequeue());
        pending.Enqueue(new Pending(group, projectId, messageId, authorId, generation));
        if (!draining) _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        draining = true;
        try
        {
            while (!lifetime.IsCancellationRequested && pending.TryDequeue(out var next))
            {
                if (!IsCurrent(next.Group, next.Generation)) continue;
                try
                {
                    var message = await gateway.QueryAsync((queries, token) =>
                        queries.GetMessageAsync(next.ProjectId, next.MessageId, token), lifetime.Token);
                    if (!IsCurrent(next.Group, next.Generation) || message.ProjectId != next.ProjectId
                        || message.MessageId != next.MessageId || message.AuthorAgentId != next.AuthorId
                        || !MentionText.MentionsSelf(message.Body, next.Group.UserCallName)) continue;
                    var item = ContractMapping.ToMessage(message,
                        id => next.Group.Members.FirstOrDefault(member => member.AgentId == id));
                    item.HasAttentionBranch = true;
                    item.AttentionBranchId = message.BranchId;
                    next.Group.NoteIncoming(item);
                }
                catch (Exception)
                {
                    // Unread/preview processing is independent. A deleted message, unavailable service or
                    // cancellation must never block the remaining notifications or log message contents.
                }
            }
        }
        finally
        {
            draining = false;
        }
    }

    private bool IsCurrent(GroupViewModel group, long generation) => !lifetime.IsCancellationRequested
        && generation == gateway.Generation && isTracked(group);

    public void Dispose() => lifetime.Cancel();

    private sealed record Pending(GroupViewModel Group, Guid ProjectId, Guid MessageId, Guid AuthorId, long Generation);
}
