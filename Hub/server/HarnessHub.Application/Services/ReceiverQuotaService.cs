using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Security;
using HarnessHub.Contracts;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Connector-authenticated quota sync (docs/contracts/receiver-quotas.md §3): live lease required, whole replacement,
/// older observations ignored, null clears. The Hub validates structure only and never interprets vendors.
/// </summary>
public sealed class ReceiverQuotaService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock) : IReceiverQuotaService
{
    public async Task<ReceiverQuotaSyncResult> SyncAsync(ReceiverQuotaSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty)
            throw Fail.Validation("A receiver instance is required.", "receiver_instance_id");
        var now = clock.UtcNow;
        var snapshot = command.Snapshot is null ? null : ReceiverQuotaRules.Validate(command.Snapshot, now);

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var connector = session.Query<Connector>().Single(item => item.Id == connectorId);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Quotas require the current live receiver lease.");

        var row = session.Query<ReceiverQuotaState>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (snapshot is null)
        {
            if (row is not null) session.Remove(row);
            row = null;
        }
        else if (row is null)
        {
            row = ReceiverQuotaState.Create(connectorId, connector.AgentId);
            row.Replace(snapshot.ObservedAt, JsonSerializer.Serialize(snapshot, HarnessJson.Options), now);
            session.Add(row);
        }
        else if (snapshot.ObservedAt >= row.ObservedAt)
        {
            // Same or newer observation replaces the whole snapshot; an older one is a late retry and keeps the stored one.
            row.Replace(snapshot.ObservedAt, JsonSerializer.Serialize(snapshot, HarnessJson.Options), now);
        }

        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new() { ConnectorId = connectorId, AcceptedObservedAt = row?.ObservedAt };
    }
}

internal static class ReceiverQuotaRules
{
    private static readonly TimeSpan FutureSkew = TimeSpan.FromMinutes(5);
    private static readonly Regex MeterId = new(@"\A[a-z0-9][a-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Signed = new(@"\A-?[0-9]{1,18}(\.[0-9]{1,12})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Unsigned = new(@"\A[0-9]{1,18}(\.[0-9]{1,12})?\z", RegexOptions.CultureInvariant);
    private static readonly Regex CurrencyCode = new(@"\A[A-Z]{3}\z", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Kinds = [ReceiverQuotaKinds.Window, ReceiverQuotaKinds.Period, ReceiverQuotaKinds.Balance, ReceiverQuotaKinds.Credits, ReceiverQuotaKinds.Other];
    private static readonly HashSet<string> Units = [ReceiverQuotaUnits.Percent, ReceiverQuotaUnits.Currency, ReceiverQuotaUnits.Tokens, ReceiverQuotaUnits.Requests, ReceiverQuotaUnits.Credits];
    private static readonly HashSet<string> Levels = [ReceiverQuotaLevels.Normal, ReceiverQuotaLevels.Low, ReceiverQuotaLevels.Critical, ReceiverQuotaLevels.Exhausted];
    private static readonly HashSet<string> Qualities = [ReceiverQuotaQualities.Reported, ReceiverQuotaQualities.Estimated];
    private static readonly HashSet<string> ErrorCodes = [ReceiverQuotaErrorCodes.Unavailable, ReceiverQuotaErrorCodes.Unauthorized, ReceiverQuotaErrorCodes.RateLimited, ReceiverQuotaErrorCodes.Unsupported];

    /// <summary>Validates every rule of receiver-quotas.md §2; messages describe the rule and never echo input.</summary>
    internal static ReceiverQuotaSnapshot Validate(ReceiverQuotaSnapshot snapshot, DateTimeOffset now)
    {
        Require(snapshot.ObservedAt <= now + FutureSkew, "snapshot.observed_at", "observed_at cannot be more than 5 minutes in the future.");
        if (snapshot.Plan is not null) Require(IsDisplayText(snapshot.Plan, 32), "snapshot.plan", "plan must be 1–32 characters without control characters.");
        if (snapshot.StaleAfterSeconds is { } stale) Require(stale is >= 60 and <= 86400, "snapshot.stale_after_seconds", "stale_after_seconds must be 60–86400.");
        Require(snapshot.Meters is { Count: <= 16 }, "snapshot.meters", "meters must be a list of at most 16 items.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var meter in snapshot.Meters)
        {
            Require(meter is not null && meter.Id is not null && MeterId.IsMatch(meter.Id) && ids.Add(meter.Id), "snapshot.meters.id",
                "meter ids must be unique and match ^[a-z0-9][a-z0-9_.-]{0,63}$.");
            Require(IsDisplayText(meter!.Label, 24), "snapshot.meters.label", "label must be 1–24 characters without control characters.");
            Require(meter.Kind is not null && Kinds.Contains(meter.Kind), "snapshot.meters.kind", "kind must be window, period, balance, credits or other.");
            Require(meter.Unit is not null && Units.Contains(meter.Unit), "snapshot.meters.unit", "unit must be percent, currency, tokens, requests or credits.");
            Require(meter.Unit == ReceiverQuotaUnits.Currency ? meter.Currency is not null && CurrencyCode.IsMatch(meter.Currency) : meter.Currency is null,
                "snapshot.meters.currency", "currency is a three-letter uppercase code, required for and only for unit=currency.");
            if (meter.UnitLabel is not null)
                Require(meter.Unit == ReceiverQuotaUnits.Credits && IsDisplayText(meter.UnitLabel, 8), "snapshot.meters.unit_label",
                    "unit_label is only for unit=credits and must be 1–8 characters.");
            if (meter.Remaining is not null)
                Require(Signed.IsMatch(meter.Remaining), "snapshot.meters.remaining", "remaining must be a decimal string with at most 18 integer and 12 fraction digits.");
            if (meter.Limit is not null)
                Require(Unsigned.IsMatch(meter.Limit), "snapshot.meters.limit", "limit must be a non-negative decimal string with at most 18 integer and 12 fraction digits.");
            if (meter.Unit == ReceiverQuotaUnits.Percent)
            {
                Require(meter.Limit is null, "snapshot.meters.limit", "percent meters imply a limit of 100 and cannot send one.");
                Require(meter.Remaining is null || decimal.Parse(meter.Remaining, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) is >= 0 and <= 100,
                    "snapshot.meters.remaining", "percent remaining must be between 0 and 100.");
            }
            if (meter.WindowSeconds is { } window)
                Require(window is >= 1 and <= 31_622_400, "snapshot.meters.window_seconds", "window_seconds must be 1–31622400.");
            if (meter.Level is not null) Require(Levels.Contains(meter.Level), "snapshot.meters.level", "level must be normal, low, critical or exhausted.");
            Require(meter.Quality is not null && Qualities.Contains(meter.Quality), "snapshot.meters.quality", "quality must be reported or estimated.");
            if (meter.ObservedAt is { } observed)
                Require(observed <= snapshot.ObservedAt, "snapshot.meters.observed_at", "a meter cannot be observed after its snapshot.");
            if (meter.LabelKey is not null)
                Require(IsKeyIdentifier(meter.LabelKey, 64), "snapshot.meters.label_key", "label_key must be a bounded identifier.");
            if (meter.LabelSubject is not null)
                Require(IsDisplayText(meter.LabelSubject, 64), "snapshot.meters.label_subject", "label_subject must be 1–64 valid characters without control characters.");
        }
        if (snapshot.Error is { } error)
        {
            Require(error.Code is not null && ErrorCodes.Contains(error.Code), "snapshot.error.code", "error.code must be unavailable, unauthorized, rate_limited or unsupported.");
            Require(error.At <= now + FutureSkew, "snapshot.error.at", "error.at cannot be more than 5 minutes in the future.");
        }
        return snapshot;
    }

    private static bool IsKeyIdentifier(string value, int maxLength) =>
        value.Length >= 1 && value.Length <= maxLength &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-');

    private static bool IsDisplayText(string? value, int maxLength) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength && !value.Any(char.IsControl) && IsWellFormed(value);

    private static bool IsWellFormed(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1])) index++;
            else if (char.IsSurrogate(value[index])) return false;
        }
        return true;
    }

    private static void Require(bool condition, string field, string message)
    {
        if (!condition) throw Fail.Validation(message, field);
    }
}

/// <summary>Desktop projection of receiver-quotas.md §4: every non-revoked connector of a live friend that synced, newest first.</summary>
internal static class AgentQuotas
{
    internal static IReadOnlyDictionary<Guid, AgentQuotaView> Load(IDataSession session, IReadOnlyList<Guid> agentIds, DateTimeOffset now)
    {
        var reports = session.QueryNoTracking<ReceiverReport>();
        var rows = (
            from state in session.QueryNoTracking<ReceiverQuotaState>()
            join connector in session.QueryNoTracking<Connector>() on state.ConnectorId equals connector.Id
            join agent in session.QueryNoTracking<Agent>() on state.AgentId equals agent.Id
            join lease in session.QueryNoTracking<ReceiverLease>() on state.ConnectorId equals lease.ConnectorId into leases
            from lease in leases.DefaultIfEmpty()
            where agentIds.Contains(state.AgentId) && !agent.Archived && connector.AgentId == state.AgentId && connector.RevokedAt == null
            select new
            {
                State = state,
                connector.HarnessName,
                Live = lease != null && now < lease.LeaseExpiresAt,
                // Manual pairing leaves the harness blank. Only read the latest report for this
                // installation, even when its lease has expired and the quota is shown offline.
                Report = lease != null && string.IsNullOrWhiteSpace(connector.HarnessName)
                    ? reports.Where(report => report.ConnectorId == state.ConnectorId && report.AgentId == state.AgentId
                            && report.InstallationId == lease.InstallationId)
                        .OrderByDescending(report => report.ReportedAt).ThenByDescending(report => report.Seq)
                        .Select(report => report.StateJson).FirstOrDefault()
                    : null
            }).ToList();
        var byAgent = rows.GroupBy(row => row.State.AgentId).ToDictionary(group => group.Key, group => group
            .OrderByDescending(row => row.State.ReceivedAt)
            .Select(row => new ReceiverQuotaSourceView
            {
                ConnectorId = row.State.ConnectorId,
                HarnessName = ReportedHarness(row.Report) ?? row.HarnessName,
                Live = row.Live,
                ReceivedAt = row.State.ReceivedAt,
                Snapshot = JsonSerializer.Deserialize<ReceiverQuotaSnapshot>(row.State.SnapshotJson, HarnessJson.Options)!
            }).ToArray());
        return agentIds.Distinct().ToDictionary(id => id, id => new AgentQuotaView { Sources = byAgent.GetValueOrDefault(id) ?? [] });
    }

    private static string? ReportedHarness(string? stateJson)
    {
        if (stateJson is null) return null;
        try
        {
            using var state = JsonDocument.Parse(stateJson);
            if (state.RootElement.ValueKind != JsonValueKind.Object || !state.RootElement.TryGetProperty("receiver", out var receiver)
                || receiver.ValueKind != JsonValueKind.Object) return null;

            string? Name(string key)
            {
                var text = receiver.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
            return Name("profile_id") ?? Name("agent_name");
        }
        catch (JsonException)
        {
            // A historical report that cannot be read must not hide a valid quota.
            return null;
        }
    }

    internal static AgentQuotaView One(IDataSession session, Guid agentId, DateTimeOffset now) => Load(session, [agentId], now)[agentId];

    /// <summary>Deleting a friend drops its quota outright (live data, not frozen like lifetime costs).</summary>
    internal static void Drop(IDataSession session, Guid agentId)
    {
        foreach (var row in session.Query<ReceiverQuotaState>().Where(row => row.AgentId == agentId).ToList()) session.Remove(row);
    }
}
