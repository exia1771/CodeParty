using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class ReceiverUsageService
{
    private static readonly Regex SourceId = new(@"\A[a-zA-Z0-9_.:-]{1,200}\z", RegexOptions.CultureInvariant);

    public async Task<ReceiverRequestUsageSyncResult> SyncRequestsAsync(ReceiverRequestUsageSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty || command.Entries is null || command.Entries.Count > 64)
            throw Fail.Validation("A receiver instance and at most 64 request entries are required.", "entries");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in command.Entries)
        {
            if (entry is null || !ValidKey(entry.RequestId) || !ValidKey(entry.EntryId) || !ValidKey(entry.RequestKey) || !seen.Add(entry.RequestId))
                throw Fail.Validation("Request, parent and native request keys must be lowercase SHA-256; request ids must be unique.", "entries.request_id");
            if (entry.Revision is < 1 or > 9_007_199_254_740_991L || entry.Source is null || !SourceId.IsMatch(entry.Source) || entry.ObservedAt == default)
                throw Fail.Validation("Request revision, observation time and source identifier are required.", "entries");
            if (entry.Status is not ("unknown" or "succeeded" or "failed" or "cancelled") ||
                (entry.StartedAt is { } start && entry.OccurredAt is { } end && end < start))
                throw Fail.Validation("Invalid request status or times.", "entries");
            ValidateModel(entry.Model);
            ValidateUsage(entry.RequestId, entry.Usage);
            foreach (var counter in new[] { entry.Usage.InputTokens, entry.Usage.OutputTokens, entry.Usage.CachedInputTokens,
                entry.Usage.ReasoningOutputTokens, entry.Usage.CacheWriteInputTokens, entry.DurationMs, entry.TtftMs, entry.HttpStatus })
            {
                if (counter is null) continue;
                if (counter.Quality is not (MetricQuality.Reported or MetricQuality.Estimated or MetricQuality.Unknown or MetricQuality.Unsupported or MetricQuality.NotApplicable))
                    throw Fail.Validation("Request metric quality must describe an observation.", "entries.metric.quality");
                ValidateCounter("entries.metric", counter);
                if (counter.Source is { } source && !SourceId.IsMatch(source))
                    throw Fail.Validation("Request metric source must be an identifier.", "entries.metric.source");
            }
            if (entry.HttpStatus?.Value is { } statusCode && (statusCode is < 100 or > 599 || entry.HttpStatus.Quality != MetricQuality.Reported))
                throw Fail.Validation("HTTP status must be a reported response code.", "entries.http_status");
            if (entry.DurationMs?.Value is not null && entry.DurationMs.Quality != MetricQuality.Reported)
                throw Fail.Validation("Request duration must be reported for the complete request.", "entries.duration_ms");
            if (entry.TtftMs?.Value is { } ttft && (entry.TtftMs.Quality != MetricQuality.Reported ||
                entry.DurationMs?.Value is { } elapsed && ttft > elapsed))
                throw Fail.Validation("TTFT must be direct request timing and cannot exceed request duration.", "entries.ttft_ms");
            if (entry.Cost is { } cost)
            {
                CommandService.ValidateCostEstimate("entries.cost", cost);
                if (cost.ModelId is not null && cost.ModelId != entry.Model?.ModelId)
                    throw Fail.Validation("Cost model ID must match the request model.", "entries.cost.model_id");
            }
        }

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Request usage requires the current live receiver lease.");

        var accepted = new List<ReceiverRequestUsageAcknowledgement>();
        foreach (var entry in command.Entries)
        {
            var parent = session.QueryNoTracking<ReceiverUsageEntryState>().SingleOrDefault(item =>
                item.ConnectorId == connectorId && item.EntryId == entry.EntryId)
                ?? throw Fail.NotFound("Completed turn usage");
            if (entry.RequestId != EntryIdOf(parent.SessionKey, entry.RequestKey))
                throw Fail.Validation("request_id must be SHA-256(session_key + ':' + request_key).", "entries.request_id");

            var canonical = entry with
            {
                StartedAt = entry.StartedAt?.ToUniversalTime(),
                OccurredAt = entry.OccurredAt?.ToUniversalTime(),
                ObservedAt = entry.ObservedAt.ToUniversalTime(),
                Cost = entry.Cost is null ? null : AgentLifetimeCosts.Canonical(entry.Cost)
            };
            var json = JsonSerializer.Serialize(canonical, HarnessJson.Options);
            var existing = session.Query<ReceiverRequestUsageState>().SingleOrDefault(item =>
                item.ConnectorId == connectorId && item.RequestId == entry.RequestId);
            if (existing is not null)
            {
                if (existing.EntryId != entry.EntryId || existing.RequestKey != entry.RequestKey || existing.Source != entry.Source ||
                    existing.Revision == entry.Revision && existing.EntryJson != json)
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "Request identity or revision already exists with different content.");
                if (entry.Revision > existing.Revision) existing.Update(entry.Revision, json);
            }
            else
                session.Add(ReceiverRequestUsageState.Create(connectorId, entry.RequestId, entry.EntryId,
                    entry.RequestKey, entry.Source, entry.Revision, json));
            accepted.Add(new() { RequestId = entry.RequestId, Revision = Math.Max(existing?.Revision ?? 0, entry.Revision) });
        }

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new() { ConnectorId = connectorId, Accepted = accepted };
    }

    private static bool ValidKey(string? value) => value is not null && Key64.IsMatch(value);
}
