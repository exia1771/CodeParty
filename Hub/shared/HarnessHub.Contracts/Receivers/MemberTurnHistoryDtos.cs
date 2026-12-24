using System.Text.Json.Serialization;

namespace HarnessHub.Contracts.Receivers;

/// <summary>Desktop-only history of completed native turns in one branch and membership.</summary>
public sealed record MemberTurnHistoryQuery
{
    public const int MaxPageSize = 100;
    public int Limit { get; init; } = 20;
    public string? Before { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IncludeSnapshots { get; init; }
}

/// <summary>The pair (ConnectorId, Turn.EntryId) identifies a receiver ledger entry.</summary>
public sealed record MemberTurnUsageView(Guid ConnectorId, ChatActivityUsageView Turn)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MemberTurnSnapshotView? Snapshot { get; init; }
}

public sealed record MemberTurnCommandView(string? Preview, string Status, long? DurationMs);
public sealed record MemberTurnTaskView(string Text, string Status);
public sealed record MemberTurnSnapshotView(
    IReadOnlyList<MemberTurnCommandView> Commands,
    IReadOnlyList<MemberTurnTaskView> Tasks,
    IReadOnlyList<string> SubagentLabels,
    int? SubagentCount,
    IReadOnlyList<string> Messages);

public sealed record MemberTurnHistoryPage
{
    public required IReadOnlyList<MemberTurnUsageView> Items { get; init; }
    public string? NextCursor { get; init; }
    public required int TotalCount { get; init; }
}
