using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

internal sealed record StoredTurnSnapshot(string TimelineTurnKey, IReadOnlyList<Guid> MessageIds,
    IReadOnlyList<string> SubagentLabels, int? SubagentCount);

/// <summary>
/// Connector-scoped, append-only usage ledger for completed ordinary-chat turns. The token
/// consumer is the reporting Receiver, never the trigger message's author.
/// </summary>
public sealed partial class ReceiverUsageService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock) : IReceiverUsageService
{
    private static readonly Regex Key64 = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public async Task<ReceiverUsageSyncResult> SyncAsync(ReceiverUsageSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty || command.Entries is null || command.Entries.Count > 64)
            throw Fail.Validation("A receiver instance and at most 64 completed turns are required.", "entries");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in command.Entries)
        {
            if (entry is null || entry.EntryId is null || !Key64.IsMatch(entry.EntryId) || !seen.Add(entry.EntryId))
                throw Fail.Validation("entry_id must be a unique lowercase SHA-256.", "entries.entry_id");
            if (entry.SessionKey is null || !Key64.IsMatch(entry.SessionKey))
                throw Fail.Validation("session_key must be a lowercase SHA-256.", "entries.session_key");
            if (entry.TurnKey is null || !Key64.IsMatch(entry.TurnKey))
                throw Fail.Validation("turn_key must be a lowercase SHA-256.", "entries.turn_key");
            if (entry.ProjectId == Guid.Empty || entry.MembershipId == Guid.Empty)
                throw Fail.Validation("project_id and membership_id are required.", "entries");
            if (!string.Equals(entry.EntryId, EntryIdOf(entry.SessionKey, entry.TurnKey), StringComparison.Ordinal))
                throw Fail.Validation("entry_id must be SHA-256(session_key + ':' + turn_key).", "entries.entry_id");
            if (entry.TurnSnapshot is { } snapshot &&
                (!entry.ActivitySourceConfirmed || snapshot.TimelineTurnKey is null || !Key64.IsMatch(snapshot.TimelineTurnKey) ||
                 snapshot.ReceivedEventIds is { Count: > 16 } || snapshot.SubagentCount is < 0 or > 200 ||
                 snapshot.SubagentLabels is { } labels && (labels.Count > 20 || labels.Count > snapshot.SubagentCount ||
                    labels.Any(label => string.IsNullOrWhiteSpace(label) || label.Length > 80 || label.Any(char.IsControl)))))
                throw Fail.Validation("Invalid native turn snapshot.", "entries.turn_snapshot");
            ValidateUsage(entry.EntryId, entry.Usage);
            ValidateModel(entry.Model);
            if (entry.Cost is not null)
            {
                CommandService.ValidateCostEstimate("entries.cost", entry.Cost);
                if (entry.Cost.ModelId is not null && entry.Model?.ModelId is { } modelId
                    && !string.Equals(entry.Cost.ModelId, modelId, StringComparison.Ordinal))
                    throw Fail.Validation("cost.model_id must match this turn's model.", "entries.cost.model_id");
            }
            if (entry.ObservedAt == default)
                throw Fail.Validation("observed_at is required.", "entries.observed_at");
            if (entry.TurnDurationMs is < 0 or > 9_007_199_254_740_991L)
                throw Fail.Validation("turn_duration_ms must be a non-negative safe integer.", "entries.turn_duration_ms");
            if (entry.OutputThroughput is { } sample)
            {
                if (string.IsNullOrWhiteSpace(sample.SampleId) || sample.SampleId.Length > 64)
                    throw Fail.Validation("output_throughput.sample_id is required.", "entries.output_throughput.sample_id");
                if (sample.Scope is not ("turn" or "session" or "call")
                    || sample.TimingBasis is not ("turn_wall" or "turn_elapsed" or "api_elapsed" or "decode")
                    || sample.TokenBasis is not ("visible_output" or "output_with_reasoning" or "main_loop_output" or "model_output_total" or "unknown"))
                    throw Fail.Validation("output_throughput bases are invalid.", "entries.output_throughput");
                if (sample.OutputTokens.Value is null || sample.OutputTokens.Value < 0 ||
                    sample.ElapsedMs.Value is null || sample.ElapsedMs.Value <= 0)
                    throw Fail.Validation("output_throughput requires known non-negative tokens and positive elapsed_ms.", "entries.output_throughput");
            }
        }

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var connector = session.Query<Connector>().Single(item => item.Id == connectorId);
        var agent = session.Query<Agent>().Single(item => item.Id == connector.AgentId);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Usage requires the current live receiver lease.");

        var accepted = new List<ReceiverUsageAcknowledgement>();
        foreach (var entry in command.Entries)
        {
            var project = session.Query<Project>().SingleOrDefault(item => item.Id == entry.ProjectId)
                ?? throw Fail.NotFound("Project");
            if (project.TeamId != agent.TeamId)
                throw Fail.NotFound("Project");
            if (entry.BranchId is { } requestedBranchId &&
                !session.Query<ConversationBranch>().Any(item => item.BranchId == requestedBranchId && item.ProjectId == project.Id))
                throw Fail.Validation("branch_id does not belong to project_id.", "entries.branch_id");

            var member = session.Query<ProjectMember>().SingleOrDefault(item =>
                item.ProjectId == entry.ProjectId && item.MembershipId == entry.MembershipId && item.AgentId == agent.Id);
            EventRecord? sourceEvent = null;
            InboxEntry? delivery = null;
            if (entry.SourceEventId is { } eventId)
            {
                sourceEvent = session.Query<EventRecord>().SingleOrDefault(item => item.EventId == eventId && item.ProjectId == entry.ProjectId);
                if (sourceEvent is not null)
                {
                    // Directed messages are agent-addressed. A clone owns a unique agent and connector,
                    // so its current selected route can also recover the branch of that delivery.
                    var currentClone = member?.ScopeBranchId is not null && member.ParticipationConnectorId == connectorId;
                    delivery = session.Query<InboxEntry>().FirstOrDefault(item =>
                        item.RecipientAgentId == agent.Id && item.EventSeq == sourceEvent.Seq &&
                        ((item.ConnectorId == connectorId && item.MembershipId == entry.MembershipId) ||
                         (currentClone && item.ConnectorId == null && item.MembershipId == null)));
                }
            }

            if (member is null && delivery is null)
                throw new BusinessException(BusinessErrorCodes.ParticipationStale,
                    "The membership is no longer current and no inbox delivery proves the historical attribution.");
            // Older receivers omitted the base route's branch. Recover it from durable
            // route evidence rather than using whichever branch is currently active.
            var branchId = entry.BranchId ?? delivery?.BranchId ?? member?.ScopeBranchId;
            if (member?.ScopeBranchId is not null && branchId is { } target && !BranchScope.Includes(session, member, target))
                throw Fail.Validation("A branch-scoped clone must report its own branch.", "entries.branch_id");
            if (delivery?.BranchId is { } deliveryBranch && branchId != deliveryBranch)
                throw Fail.Validation("branch_id does not match the delivery branch.", "entries.branch_id");
            var attribution = delivery is not null ? "inbox_history" : "membership";

            var coveredByRun = IsCoveredByRun(session, sourceEvent, entry.ProjectId, entry.OccurredAt);

            var usageJson = JsonSerializer.Serialize(entry.Usage, HarnessJson.Options);
            var costJson = entry.Cost is null ? null : JsonSerializer.Serialize(AgentLifetimeCosts.Canonical(entry.Cost), HarnessJson.Options);
            var throughputJson = entry.OutputThroughput is null ? null : JsonSerializer.Serialize(entry.OutputThroughput, HarnessJson.Options);
            var occurredAt = entry.OccurredAt?.ToUniversalTime();
            var existing = session.Query<ReceiverUsageEntryState>().SingleOrDefault(item =>
                item.ConnectorId == connectorId && item.EntryId == entry.EntryId);
            if (existing is not null)
            {
                if (!string.Equals(existing.SessionKey, entry.SessionKey, StringComparison.Ordinal) ||
                    !string.Equals(existing.TurnKey, entry.TurnKey, StringComparison.Ordinal) ||
                    existing.ProjectId != entry.ProjectId || existing.MembershipId != entry.MembershipId ||
                    existing.BranchId != branchId || existing.SourceEventId != entry.SourceEventId ||
                    existing.OccurredAt != occurredAt || existing.ModelProvider != entry.Model?.Provider ||
                    existing.ModelId != entry.Model?.ModelId || existing.UsageJson != usageJson ||
                    existing.CostJson != costJson)
                {
                    throw new BusinessException(BusinessErrorCodes.VersionConflict,
                        "A completed-turn entry already exists with different content.");
                }
                accepted.Add(new() { EntryId = entry.EntryId });
                continue;
            }

            if (session.Query<ReceiverUsageEntryState>().Any(item => item.ConnectorId == connectorId &&
                item.SessionKey == entry.SessionKey && item.TurnKey == entry.TurnKey))
                throw new BusinessException(BusinessErrorCodes.VersionConflict,
                    "This native turn was already reported under another entry id.");

            // Display proof never changes accounting, attribution buckets or the entry identity.
            // A legacy SourceEventId may have come from the route's then-current input.
            var stored = ReceiverUsageEntryState.Create(
                connectorId, entry.EntryId, entry.SessionKey, entry.TurnKey, agent.Id, agent.TeamId,
                entry.ProjectId, entry.MembershipId, branchId, project.ConversationKind,
                entry.SourceEventId, occurredAt, entry.ObservedAt.ToUniversalTime(), now,
                entry.Model?.Provider, entry.Model?.ModelId, usageJson, costJson, entry.TurnDurationMs, throughputJson,
                attribution, coveredByRun);
            if (entry.ActivitySourceConfirmed && branchId is { } provedBranch && entry.SourceEventId is { } provedEvent)
            {
                var resolver = new ActivitySourceResolver(session, entry.ProjectId, provedBranch);
                if (resolver.Delivered(entry.MembershipId, agent.Id, connectorId, provedEvent) is { } source)
                {
                    string? json = null;
                    if (entry.TurnSnapshot is { } proof)
                    {
                        // A shared action id is not evidence that every native turn received the same input.
                        var messages = new List<Guid>();
                        foreach (var id in (proof.ReceivedEventIds ?? []).Distinct())
                        {
                            var input = resolver.Delivered(entry.MembershipId, agent.Id, connectorId, id);
                            if (input is { Event.Type: "message.created", MessageId: { } messageId } &&
                                (id == provedEvent || input.Event.Seq > source.Event.Seq && ReceiverTurnSteering.IsRequested(input.Event) &&
                                    resolver.VisibleMessage(messageId)?.AuthorKind == "user"))
                                messages.Add(messageId);
                        }
                        json = JsonSerializer.Serialize(new StoredTurnSnapshot(proof.TimelineTurnKey, messages,
                            proof.SubagentLabels ?? [], proof.SubagentCount), HarnessJson.Options);
                    }
                    stored.ConfirmActivitySource(json);
                }
            }
            session.Add(stored);
            accepted.Add(new() { EntryId = entry.EntryId });
        }

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new() { ConnectorId = connectorId, Accepted = accepted };
    }

    private static string EntryIdOf(string sessionKey, string turnKey) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(sessionKey + ":" + turnKey)));

    private static bool IsCoveredByRun(IDataSession session, EventRecord? sourceEvent, Guid projectId, DateTimeOffset? occurredAt)
    {
        if (sourceEvent is null || occurredAt is null) return false;
        if (ReadMessageId(sourceEvent.PayloadJson) is not { } messageId) return false;
        var message = session.Query<Message>().SingleOrDefault(item => item.Id == messageId && item.ProjectId == projectId);
        if (message?.TaskId is not { } taskId) return false;
        var runs = session.Query<Run>().Where(run => run.TaskId == taskId).ToList();
        foreach (var run in runs)
        {
            if (run.StartedAt > occurredAt || run.EndedAt is { } ended && occurredAt >= ended) continue;
            var spans = session.Query<ExecutionSpan>().Where(span => span.RunId == run.Id).Select(span => span.Id).ToList();
            if (spans.Count == 0) continue;
            if (session.Query<TelemetryReport>().Any(report => spans.Contains(report.SpanId))) return true;
        }

        return false;
    }

    private static Guid? ReadMessageId(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.TryGetProperty("message_id", out var messageId) &&
                messageId.ValueKind == JsonValueKind.String && messageId.TryGetGuid(out var id))
            {
                return id;
            }
        }
        catch (JsonException)
        {
            // A malformed historical event cannot prove a Run overlap; keep the entry countable.
        }

        return null;
    }

    private static void ValidateModel(ReceiverUsageModel? model)
    {
        if (model is null) return;
        if (string.IsNullOrWhiteSpace(model.ModelId) || model.ModelId.Length > 512 || model.ModelId.Any(char.IsControl))
            throw Fail.Validation("model_id must be a non-empty string of at most 512 characters.", "entries.model.model_id");
        if (model.Provider is { } provider &&
            (string.IsNullOrWhiteSpace(provider) || provider.Length > 200 || provider.Any(char.IsControl)))
            throw Fail.Validation("provider must be a non-empty string of at most 200 characters.", "entries.model.provider");
    }

    private static void ValidateUsage(string entryId, ReceiverRuntimeUsage? usage)
    {
        var path = $"entries[{entryId}].usage";
        if (usage is null)
            throw Fail.Validation("usage is required.", path);
        if (!string.Equals(usage.Coverage, "self", StringComparison.Ordinal))
            throw Fail.Validation("A completed-turn ledger entry requires coverage=self.", path + ".coverage");

        ValidateCounter(path + ".input_tokens", usage.InputTokens);
        ValidateCounter(path + ".output_tokens", usage.OutputTokens);
        ValidateCounter(path + ".cached_input_tokens", usage.CachedInputTokens);
        ValidateCounter(path + ".reasoning_output_tokens", usage.ReasoningOutputTokens);
        if (usage.CacheWriteInputTokens is { } write)
        {
            ValidateCounter(path + ".cache_write_input_tokens", write);
            if (write.Value is { } written && usage.InputTokens.Value is { } input)
            {
                if (written > input)
                    throw Fail.Validation("Cache write tokens must be a subset of input.", path + ".cache_write_input_tokens");
                if (usage.CachedInputTokens.Value is { } read && read > input - written)
                    throw Fail.Validation("Cache read and write tokens must be disjoint subsets of input.", path + ".cache_write_input_tokens");
            }
        }
    }

    private static void ValidateCounter(string path, CounterValue? counter)
    {
        if (counter is null)
            throw Fail.Validation("A counter is required.", path);
        if (counter.Value is { } value && value is < 0 or > 9_007_199_254_740_991L)
            throw Fail.Validation("Counter values must be non-negative safe integers.", path + ".value");
        if (counter.Quality is MetricQuality.Reported or MetricQuality.Estimated)
        {
            if (counter.Value is null)
                throw Fail.Validation("A reported or estimated counter needs a value.", path + ".value");
            if (string.IsNullOrWhiteSpace(counter.Source) || counter.Source.Length > 200)
                throw Fail.Validation("A reported or estimated counter needs a source.", path + ".source");
        }
        else if (counter.Value is not null)
        {
            throw Fail.Validation("An unknown or unsupported counter cannot carry a value.", path + ".value");
        }
    }
}
