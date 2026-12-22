using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Windows.Input;
using HarnessHub.Client.Data;
using HarnessHub.Client.Localization;
using HarnessHub.Client.Mvvm;
using HarnessHub.Client.Presentation;
using HarnessHub.Client.ViewModels.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Telemetry;

namespace HarnessHub.Client.ViewModels.Members;

public sealed partial class MemberDetailCardViewModel
{
    private const int CollapsedTurnLimit = 3;
    private sealed record HistoryScope(ConversationBranchesViewModel Branches, long Generation, Guid ProjectId,
        Guid BranchId, Guid MembershipId, Guid AgentId, long ClearedAfterSeq);

    private readonly List<TurnSnapshot> history = [];
    private readonly HashSet<(Guid Connector, string Entry)> historyKeys = [];
    private HistoryScope? historyScope;
    private CancellationTokenSource? historyRead;
    private DateTimeOffset? latestCompletion;
    private bool wasRunning;
    private string? nextCursor;
    private string? retryCursor;
    private bool historyExpanded;

    public int HistoryCount { get; private set; }
    public string HistorySummary { get; private set; } = string.Empty;
    public string? HistoryError { get; private set; }
    public bool IsReadingHistory => historyRead is not null;
    public bool ShowTurnSection => HasTurns || IsReadingHistory || HistoryError is not null;
    public bool CanToggleHistory => history.Count > CollapsedTurnLimit;
    public bool CanLoadMore => HistoryError is null && !IsReadingHistory && nextCursor is not null && (historyExpanded || !CanToggleHistory);
    public string HistoryToggleText => Loc.T(historyExpanded ? "Member.Card.HideHistory" : "Member.Card.ShowHistory");
    public string HistorySubtotalLabel => Loc.T(history.Count != HistoryCount ? "Member.Card.LoadedTotal" : "Member.Card.HistoryTotal");
    public string HistoryCaption => history.Count == 0
        ? Loc.T(!HasTurns ? "Member.Card.Turns" : Turns[^1].IsRunning ? "Member.Card.TurnRunning" : "Member.Card.LatestTurn")
        : Loc.F("Member.Card.ReportedHistory", history.Count == HistoryCount ? $"{HistoryCount}" : $"{history.Count}/{HistoryCount}");

    public ICommand ToggleHistoryCommand { get; }
    public ICommand MoreHistoryCommand { get; }
    public ICommand RetryHistoryCommand { get; }

    private HistoryScope? ResolveHistoryScope()
    {
        if (member is not { MembershipId: Guid id, AgentId: Guid agent }
            || group is not { ProjectId: Guid project, Branches: { ViewedBranchId: Guid branch } branches }
            || branch == Guid.Empty
            || group.FindCurrentMember(member) is not { } current || current.MembershipId != id || current.AgentId != agent)
            return null;
        return new(branches, branches.Gateway.Generation, project, branch, id, agent, branches.ViewedHistoryClearedAfterSeq);
    }

    private void OnHistoryCleared(Guid branchId)
    {
        if (historyScope?.BranchId == branchId) Refresh(member, group, loadHistory: true);
    }

    private void OnBranchListChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConversationBranchesViewModel.IsListLoaded)
            && historyScope is { } scope && scope.ClearedAfterSeq != scope.Branches.ViewedHistoryClearedAfterSeq)
            Refresh(member, group, loadHistory: true);
    }

    private void UpdateHistoryScope(bool enabled, bool reset)
    {
        var next = enabled ? ResolveHistoryScope() : null;
        var running = member?.Receiver is { IsLive: true } receiver && (receiver.IsResponding || receiver.ActiveTurn is not null);
        var completed = member?.ChatRuntime?.Runtime.Turn?.EndedAt;
        var ended = (wasRunning && !running) || (completed is not null && completed != latestCompletion);
        latestCompletion = completed;
        wasRunning = running;
        if (next == historyScope && !reset)
        {
            // Re-read the first page on completion, but never throw away a reader's older pages.
            if (next is not null && ended && !IsReadingHistory && !historyExpanded) _ = ReadHistoryAsync(null);
            return;
        }

        if (historyScope is not null)
        {
            historyScope.Branches.HistoryCleared -= OnHistoryCleared;
            historyScope.Branches.PropertyChanged -= OnBranchListChanged;
        }
        historyRead?.Cancel();
        historyRead = null;
        historyScope = next;
        ClearHistory();
        HistoryError = null;
        Turns.Clear();
        expandedTurnKeys.Clear();
        if (next is not null)
        {
            next.Branches.HistoryCleared += OnHistoryCleared;
            next.Branches.PropertyChanged += OnBranchListChanged;
        }
        if (next?.Branches.Gateway.SupportsMemberTurnHistory == true) _ = ReadHistoryAsync(null);
        else NotifyHistoryChanged();
    }

    private void ClearHistory()
    {
        history.Clear();
        historyKeys.Clear();
        historyExpanded = false;
        nextCursor = retryCursor = null;
        HistoryCount = 0;
        HistorySummary = string.Empty;
        input = output = duration = default;
    }

    private void ToggleHistory()
    {
        if (!CanToggleHistory) return;
        historyExpanded = !historyExpanded;
        RefreshTurns();
        NotifyHistoryChanged();
    }

    private async Task ReadHistoryAsync(string? before)
    {
        if (historyScope is not { } scope || historyRead is not null || !scope.Branches.Gateway.SupportsMemberTurnHistory) return;
        using var read = new CancellationTokenSource();
        historyRead = read;
        HistoryError = null;
        NotifyHistoryChanged();
        try
        {
            var page = await scope.Branches.Gateway.AdminAsync(scope.Generation, read.Token, admin =>
                admin.GetMemberTurnHistoryAsync(scope.ProjectId, scope.BranchId, scope.MembershipId,
                    new MemberTurnHistoryQuery { Before = before }, read.Token));
            if (read.IsCancellationRequested || scope != ResolveHistoryScope()) return;
            if (before is null) ClearHistory();
            foreach (var entry in page.Items)
            {
                if (historyKeys.Add((entry.ConnectorId, entry.Turn.EntryId)))
                    history.Add(HistoryTurn(entry));
            }
            nextCursor = page.NextCursor;
            HistoryCount = page.TotalCount;
            HistorySummary = string.Join("   ", new[]
            {
                input.Display("↑ ", history.Count), output.Display("↓ ", history.Count),
                duration.Display("", history.Count, milliseconds: true)
            }.OfType<string>());
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested || scope.Branches.Gateway.Generation != scope.Generation) { }
        catch (Exception exception)
        {
            if (read.IsCancellationRequested || scope != ResolveHistoryScope()) return;
            var failure = UiError.From(exception);
            retryCursor = before;
            if (failure.Code is BusinessErrorCodes.InvalidCursor or BusinessErrorCodes.NotFound)
                ClearHistory();
            HistoryError = failure.Code == BusinessErrorCodes.InvalidCursor
                ? Loc.T("Member.Card.HistoryChanged") : failure.Message;
        }
        finally
        {
            if (ReferenceEquals(historyRead, read))
            {
                historyRead = null;
                RefreshTurns();
                NotifyHistoryChanged();
            }
        }
    }

    private void NotifyHistoryChanged()
    {
        foreach (var property in new[] { nameof(HistoryCount), nameof(HistorySummary), nameof(HistoryCaption), nameof(HistorySubtotalLabel),
            nameof(HistoryToggleText), nameof(CanToggleHistory), nameof(CanLoadMore), nameof(HistoryError),
            nameof(IsReadingHistory), nameof(ShowTurnSection) })
            OnPropertyChanged(property);
    }

    private MetricSum input;
    private MetricSum output;
    private MetricSum duration;

    // Each metric has its own coverage. An absent duration contributes neither a value nor a sample.
    private struct MetricSum
    {
        private BigInteger total;
        private int samples;
        private bool estimated;

        public void Add(CounterValue? value)
        {
            if (!MemberRuntimeCardViewModel.IsKnownCounter(value)) return;
            estimated |= value!.Quality == MetricQuality.Estimated;
            Add(value.Value);
        }

        public void Add(long? value)
        {
            if (value is null) return;
            total += value.Value;
            samples++;
        }

        public readonly string? Display(string prefix, int count, bool milliseconds = false)
        {
            if (samples == 0) return null;
            var number = milliseconds ? MetricText.ReadableDuration((double)total) : MetricText.Readable(total);
            return prefix + (estimated ? "≈" : "") + number + (samples < count ? "*" : "");
        }
    }

    private TurnSnapshot HistoryTurn(MemberTurnUsageView entry)
    {
        var turn = entry.Turn;
        var time = (turn.OccurredAt ?? turn.ObservedAt).ToLocalTime();
        var usage = turn.Usage.Coverage == "unsupported" ? null : turn.Usage;
        var (rate, unit) = FormatThroughputParts(turn.OutputThroughput);
        input.Add(usage?.InputTokens);
        output.Add(usage?.OutputTokens);
        duration.Add(turn.TurnDurationMs);
        return new TurnSnapshot(
            Key: $"{entry.ConnectorId:N}/{turn.EntryId}",
            TimeText: time.ToString("HH:mm", CultureInfo.InvariantCulture),
            IsRunning: false, RunningSummary: string.Empty,
            ElapsedText: turn.TurnDurationMs is { } ms ? MetricText.ReadableDuration(ms) : string.Empty,
            InputText: FormatKnownTokens(usage?.InputTokens), OutputText: FormatKnownTokens(usage?.OutputTokens),
            CachedText: FormatKnownTokens(usage?.CachedInputTokens), ReasoningText: FormatKnownTokens(usage?.ReasoningOutputTokens),
            ThroughputValue: rate, ThroughputUnit: unit, ToolCount: null,
            CostText: FormatTurnCost(turn.Cost), IsCostPartial: ReceiverCostText.IsPartial(turn.Cost),
            ExactInput: ExactTokens(usage?.InputTokens), ExactOutput: ExactTokens(usage?.OutputTokens),
            Timestamp: time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
    }

    private static string? ExactTokens(CounterValue? counter) => MemberRuntimeCardViewModel.IsKnownCounter(counter)
        ? (counter!.Quality == MetricQuality.Estimated ? "≈" : "") + counter.Value!.Value.ToString("N0", CultureInfo.InvariantCulture)
        : null;

    private static string? FormatTurnCost(ReceiverCostEstimate? estimate)
    {
        if (!ReceiverCostText.HasEstimate(estimate)) return null;
        return string.Join(" · ", estimate!.Amounts.Select(amount =>
        {
            // Only the first three fractional digits affect cent rounding. Avoid rounding a
            // long fixed-point amount once during parsing and again when choosing the cents.
            var point = amount.Amount.IndexOf('.');
            var length = point < 0 ? amount.Amount.Length : Math.Min(point + 4, amount.Amount.Length);
            if (!decimal.TryParse(amount.Amount.AsSpan(0, length), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                return ReceiverCostText.CompactValue(amount.Currency, amount.Amount);
            var rounded = Math.Round(number, 2, MidpointRounding.AwayFromZero).ToString("F2", CultureInfo.InvariantCulture);
            return amount.Currency.Equals("USD", StringComparison.OrdinalIgnoreCase) ? "$" + rounded : $"{amount.Currency} {rounded}";
        }));
    }
}
