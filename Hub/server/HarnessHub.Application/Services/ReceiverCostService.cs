using System.Globalization;
using System.Numerics;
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

public sealed class ReceiverCostService(IDataSessionFactory sessions, IPrincipalAccessor accessor, IClock clock) : IReceiverCostService
{
    private static readonly Regex ScopeFormat = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

    public async Task<ReceiverCostSyncResult> SyncAsync(ReceiverCostSync command, CancellationToken cancellationToken = default)
    {
        if (command is null || command.ReceiverInstanceId == Guid.Empty || command.Scopes is null || command.Scopes.Count > 64)
            throw Fail.Validation("A receiver instance and at most 64 cumulative scopes are required.", "scopes");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var validated = command.Scopes.Select(scope =>
        {
            if (scope is null || scope.ScopeId is null || !ScopeFormat.IsMatch(scope.ScopeId) || !seen.Add(scope.ScopeId)
                || scope.Revision is < 1 or > 9_007_199_254_740_991L || scope.Estimate is null)
                throw Fail.Validation("Scopes must have unique SHA-256 identities, positive safe revisions and estimates.", "scopes");
            CommandService.ValidateCostEstimate("scopes.estimate", scope.Estimate);
            if (scope.Estimate.ModelId is not null || scope.Estimate.PricingVersion is not null)
                throw Fail.Validation("Cumulative scope estimates cannot name one model or price version.", "scopes.estimate");
            return scope with { Estimate = AgentLifetimeCosts.Canonical(scope.Estimate) };
        }).ToArray();

        await using var session = await sessions.BeginWriteAsync(cancellationToken);
        var now = clock.UtcNow;
        var connectorId = ReceiverModelSettingsRules.RequireReceiver(session, accessor.Current, now);
        var connector = session.Query<Connector>().Single(item => item.Id == connectorId);
        var lease = session.Query<ReceiverLease>().SingleOrDefault(item => item.ConnectorId == connectorId);
        if (lease?.IsHeldBy(command.ReceiverInstanceId, now) != true)
            throw new BusinessException(BusinessErrorCodes.ReceiverConflict, "Costs require the current live receiver lease.");
        var accepted = new List<ReceiverCostAcknowledgement>();
        foreach (var scope in validated)
        {
            var row = session.Query<ReceiverCostScopeState>().SingleOrDefault(item => item.ConnectorId == connectorId && item.ScopeId == scope.ScopeId);
            var json = JsonSerializer.Serialize(scope.Estimate, HarnessJson.Options);
            if (row is null)
            {
                row = ReceiverCostScopeState.Create(connectorId, scope.ScopeId, connector.AgentId);
                row.Update(scope.Revision, json, now);
                session.Add(row);
            }
            else if (scope.Revision == row.Revision && row.EstimateJson != json)
                throw new BusinessException(BusinessErrorCodes.VersionConflict, "A cost revision already has different content.");
            else if (scope.Revision > row.Revision)
            {
                var previous = JsonSerializer.Deserialize<ReceiverCostEstimate>(row.EstimateJson, HarnessJson.Options)!;
                var nextAmounts = scope.Estimate.Amounts.ToDictionary(item => item.Currency, item => AgentLifetimeCosts.Units(item.Amount), StringComparer.Ordinal);
                if (previous.Completeness == "partial" && scope.Estimate.Completeness == "complete" ||
                    previous.Amounts.Any(item => !nextAmounts.TryGetValue(item.Currency, out var next) || next < AgentLifetimeCosts.Units(item.Amount)))
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "Cumulative cost snapshots cannot remove or reduce known amounts or erase gaps.");
                row.Update(scope.Revision, json, now);
            }
            accepted.Add(new() { ScopeId = row.ScopeId, Revision = row.Revision });
        }
        await session.SaveChangesAsync(cancellationToken);
        await session.CommitAsync(cancellationToken);
        return new() { ConnectorId = connectorId, Accepted = accepted };
    }
}

internal static class AgentLifetimeCosts
{
    private static readonly BigInteger Scale = BigInteger.Pow(10, 12);
    internal static BigInteger Units(string amount)
    {
        var parts = amount.Split('.');
        return BigInteger.Parse(parts[0], CultureInfo.InvariantCulture) * Scale +
            (parts.Length == 2 ? BigInteger.Parse(parts[1].PadRight(12, '0'), CultureInfo.InvariantCulture) : BigInteger.Zero);
    }

    internal static string Format(BigInteger amount)
    {
        var whole = BigInteger.DivRem(amount, Scale, out var fraction);
        return whole.ToString(CultureInfo.InvariantCulture) + (fraction.IsZero ? string.Empty : "." + fraction.ToString("D12", CultureInfo.InvariantCulture).TrimEnd('0'));
    }

    internal static ReceiverCostEstimate Canonical(ReceiverCostEstimate estimate) => estimate with
    {
        Amounts = estimate.Amounts.OrderBy(item => item.Currency, StringComparer.Ordinal)
            .Select(item => item with { Amount = Format(Units(item.Amount)) }).ToArray()
    };

    internal static AgentLifetimeCostView Empty(bool frozen) => new()
    {
        Estimate = new() { Amounts = [], Quality = "unknown", Completeness = "unknown", Source = "receiver.configured_prices" },
        IsFrozen = frozen
    };

    internal static IReadOnlyDictionary<Guid, AgentLifetimeCostView> Load(IDataSession session, IReadOnlyList<Guid> ids)
    {
        var agents = session.QueryNoTracking<Agent>().Where(agent => ids.Contains(agent.Id)).ToList();
        var rows = session.QueryNoTracking<ReceiverCostScopeState>().Where(row => ids.Contains(row.AgentId)).ToList().GroupBy(row => row.AgentId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        return agents.ToDictionary(agent => agent.Id, agent =>
        {
            var scopes = rows.GetValueOrDefault(agent.Id) ?? [];
            var sums = new SortedDictionary<string, BigInteger>(StringComparer.Ordinal);
            foreach (var row in scopes)
                foreach (var item in JsonSerializer.Deserialize<ReceiverCostEstimate>(row.EstimateJson, HarnessJson.Options)!.Amounts)
                    sums[item.Currency] = sums.GetValueOrDefault(item.Currency) + Units(item.Amount);
            return new AgentLifetimeCostView
            {
                Estimate = new() { Amounts = sums.Select(pair => new ReceiverCostAmount { Currency = pair.Key, Amount = Format(pair.Value) }).ToArray(),
                    Quality = sums.Count == 0 ? "unknown" : "estimated", Completeness = sums.Count == 0 ? "unknown" : "partial", Source = "receiver.configured_prices" },
                UpdatedAt = scopes.Length == 0 ? null : scopes.Max(row => row.UpdatedAt),
                IsFrozen = agent.Archived
            };
        });
    }

    internal static AgentLifetimeCostView One(IDataSession session, Guid id) => Load(session, [id])[id];
}
