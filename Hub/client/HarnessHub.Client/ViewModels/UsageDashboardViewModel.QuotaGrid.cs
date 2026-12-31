using System.Collections.ObjectModel;
using System.Globalization;
using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Members;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels;

public enum UsageQuotaGridOrder { Default, FiveHours, Weekly }

public sealed record UsageQuotaBalance(string Label, string Value);

public sealed record UsageQuotaPeriod(
    string Label, string Value, double Ratio, UsageQuotaGridOrder Period, DateTimeOffset? Reset, bool IsInactive)
{
    public bool HasReset => Reset.HasValue;
    public string ResetText => Reset?.ToLocalTime().ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture)
        ?? Loc.T("Usage.Quota.Grid.ResetUnavailable");
    public string AccessibleText => HasReset
        ? $"{Label} {Value} · {Loc.T("Usage.Quota.Grid.Reset")} · {ResetText}"
        : $"{Label} {Value} · {ResetText}";
}

public sealed record UsageQuotaPool(
    Guid ConnectorId, string Name, string Owner, string Detail, IReadOnlyList<UsageQuotaBalance> Balances,
    IReadOnlyList<UsageQuotaPeriod> Periods, string Status)
{
    public string? ReceiverLabel { get; init; }
    public string Prefix { get; init; } = Owner == Name ? "" : $"{Owner} · ";
    public string DisplayName => Prefix + Name;
    public bool HasPeriodStatus => Periods.Count > 0 && Status.Length != 0;
    public bool HasStandaloneStatus => Periods.Count == 0 && Status.Length != 0;

    internal double SortValue(UsageQuotaGridOrder order) => Periods
        .Where(p => p.Period == order && !p.IsInactive && !double.IsNaN(p.Ratio))
        .Select(p => p.Ratio).DefaultIfEmpty(double.PositiveInfinity).Min();
}

public sealed partial class UsageDashboardViewModel
{
    private UsageQuotaGridOrder quotaGridOrder;

    public UsageQuotaGridOrder QuotaGridOrder
    {
        get => quotaGridOrder;
        set
        {
            SetProperty(ref quotaGridOrder, value);
            RebuildQuotaPools(QuotaClock());
        }
    }

    public string QuotaGridSortText => Loc.T($"Usage.Quota.Grid.{QuotaGridOrder}");
    private readonly ObservableCollection<UsageQuotaPool> quotaPools = [];
    public IReadOnlyList<UsageQuotaPool> QuotaPools => quotaPools;
    public string QuotaGridStatus => HasQuotaError ? QuotaError!
        : IsQuotaUnsupported ? QuotaUnsupportedText
        : QuotaPools.Count != 0 ? ""
        : Loc.T(IsQuotasLoading ? "Common.Loading" : "Usage.Quota.EmptyTitle");

    private void RebuildQuotaPools(DateTimeOffset now)
    {
        var selected = SelectedFriend.AgentId;
        var pools = new List<UsageQuotaPool>();
        // The snapshot cache already keeps only the newest source per connector. Meter ids
        // and labels are scoped to that connector, never account identities across sources.
        foreach (var item in cachedReportedQuotas)
            if (selected is null || selected == item.AgentId)
                AddQuotaPools(pools, item, now);
        foreach (var item in cachedUnreportedQuotas)
            if (selected is null || selected == item.AgentId)
                pools.Add(new(item.ConnectorId, item.HarnessName, quotaFriends[item.AgentId].Name,
                    $"{quotaFriends[item.AgentId].Name} · {FormatReceiverDisplayName(item.HarnessName, item.DisplayTag)}",
                    [], [], Loc.T("Usage.Quota.UnreportedTag")) { ReceiverLabel = item.DisplayTag });

        // Resolve duplicate labels before sorting so the same receiver keeps its caption.
        foreach (var peers in pools.Select((pool, index) => (pool, index))
                     .GroupBy(item => (item.pool.Owner, item.pool.Name)).Where(group => group.Count() > 1))
        {
            var ordinal = 0;
            foreach (var (pool, index) in peers.OrderBy(item => item.pool.ConnectorId))
            {
                ordinal++;
                var tag = pool.ReceiverLabel;
                if (string.IsNullOrEmpty(tag) || peers.Count(other => other.pool.ReceiverLabel == tag) > 1)
                    tag = $"#{ordinal}";
                pools[index] = pool with { Prefix = $"{pool.Owner} / {tag} · " };
            }
        }
        IReadOnlyList<UsageQuotaPool> ordered = QuotaGridOrder == UsageQuotaGridOrder.Default
            ? pools : pools.OrderBy(p => p.SortValue(QuotaGridOrder)).ToArray();
        UpdateItems(quotaPools, ordered, static (a, b) =>
            a.ConnectorId == b.ConnectorId && a.Name == b.Name && a.Prefix == b.Prefix && a.Detail == b.Detail
            && a.Status == b.Status && a.Balances.SequenceEqual(b.Balances) && a.Periods.SequenceEqual(b.Periods));
        OnPropertyChanged(nameof(QuotaGridStatus));
        OnPropertyChanged(nameof(QuotaGridSortText));
    }

    private void AddQuotaPools(List<UsageQuotaPool> pools, CachedQuotaConnector item, DateTimeOffset now)
    {
        var source = item.Source;
        var snapshot = source.Snapshot;
        var staleAfter = snapshot.StaleAfterSeconds is { } seconds and > 0
            ? TimeSpan.FromSeconds(seconds) : DefaultQuotaStaleAfter;
        var detail = $"{quotaFriends[item.AgentId].Name} · {FormatReceiverDisplayName(item.HarnessName, item.DisplayTag)}";
        if (snapshot.Plan is { Length: > 0 } plan) detail += " · " + plan;
        detail += " · " + Loc.T("Member.0353") + QuotaText.When(snapshot.ObservedAt, now);

        // A receiver may identify multiple groups within its snapshot, e.g. Gemini and
        // Claude/GPT. Unscoped balances belong to the source and are shown just once.
        var groups = snapshot.Meters.Where(m => m.Unit == ReceiverQuotaUnits.Percent)
            .Select(GroupName).Distinct().ToList();
        if (groups.Count == 0) groups.Add("");
        var balances = snapshot.Meters.Where(m => m.Unit != ReceiverQuotaUnits.Percent).ToArray();
        foreach (var key in groups)
        {
            var periods = new List<UsageQuotaPeriod>();
            var amounts = new List<UsageQuotaBalance>();
            var notes = new List<string>();
            if (snapshot.Error is { } error)
                notes.Add(Loc.F("Usage.Quota.Badge.RefreshFailed", QuotaText.Error(error.Code)));
            if (!source.Live) notes.Add(Loc.T("Member.0364"));
            if (snapshot.Meters.Count == 0 && snapshot.Error is null)
                notes.Add(Loc.T("Usage.Quota.EmptyMeters"));

            foreach (var meter in snapshot.Meters)
            {
                if (meter.Unit != ReceiverQuotaUnits.Percent || GroupName(meter) != key) continue;
                var vm = new QuotaMeterViewModel(meter, snapshot.ObservedAt, staleAfter, source.Live, now);
                if (vm.IsStale) notes.Add(vm.StateText);
                if (vm.IsEstimated) notes.Add(vm.QualityText);
                var label = key.Length == 0 ? vm.Label : QuotaText.Label(meter with { LabelSubject = null });
                var period = meter.WindowSeconds switch
                {
                    18000 => UsageQuotaGridOrder.FiveHours,
                    604800 => UsageQuotaGridOrder.Weekly,
                    null when meter.LabelKey?.Trim() is "five_hours" or "group_five_hours" or "model_quota_five_hours"
                        => UsageQuotaGridOrder.FiveHours,
                    null when meter.LabelKey?.Trim() is "weekly" or "group_weekly" or "model_quota_weekly"
                        => UsageQuotaGridOrder.Weekly,
                    null when label == Loc.T("Quota.Label.FiveHours") => UsageQuotaGridOrder.FiveHours,
                    null when label == Loc.T("Quota.Label.Weekly") => UsageQuotaGridOrder.Weekly,
                    _ => UsageQuotaGridOrder.Default
                };
                var value = vm.Ratio is > 0 and < 0.005 ? "<1%" : vm.CompactValueText;
                periods.Add(new(label, value, vm.Ratio, period, meter.ResetsAt,
                    vm.IsStale || vm.IsOffline || snapshot.Error is not null));
            }
            foreach (var balance in balances)
            {
                var target = balance.LabelSubject is { } subject && groups.Contains(subject) ? subject : groups[0];
                if (target != key) continue;
                var vm = new QuotaMeterViewModel(balance, snapshot.ObservedAt, staleAfter, source.Live, now);
                if (vm.IsStale) notes.Add(vm.StateText);
                if (vm.IsEstimated) notes.Add(vm.QualityText);
                var label = balance.LabelSubject == key || balance.LabelSubject == balance.Currency
                    ? QuotaText.Label(balance with { LabelSubject = null }) : vm.Label;
                var value = balance.Unit == ReceiverQuotaUnits.Credits ? vm.CompactValueText : vm.ValueText;
                amounts.Add(new(label, value));
            }

            var name = key.Length == 0 ? item.HarnessName
                : snapshot.Meters.Any(m => m.LabelSubject == key && m.LabelKey is "group_five_hours" or "group_weekly")
                    ? key : $"{item.HarnessName} · {key}";
            pools.Add(new(item.ConnectorId, name, quotaFriends[item.AgentId].Name, detail, amounts, periods,
                string.Join(" · ", notes.Distinct())) { ReceiverLabel = item.DisplayTag });
        }

        static string GroupName(ReceiverQuotaMeter meter) => meter.LabelKey is
            "group_five_hours" or "group_weekly" or "five_hours" or "weekly" or "primary_quota" or "secondary_quota"
            ? meter.LabelSubject?.Trim() ?? "" : "";
    }
}
