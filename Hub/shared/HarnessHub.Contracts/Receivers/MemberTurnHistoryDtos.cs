namespace HarnessHub.Contracts.Receivers;

/// <summary>Desktop-only history of completed native turns in one branch and membership.</summary>
public sealed record MemberTurnHistoryQuery
{
    public const int MaxPageSize = 100;
    public int Limit { get; init; } = 20;
    public string? Before { get; init; }
}

/// <summary>The pair (ConnectorId, Turn.EntryId) identifies a receiver ledger entry.</summary>
public sealed record MemberTurnUsageView(Guid ConnectorId, ChatActivityUsageView Turn);

public sealed record MemberTurnHistoryPage
{
    public required IReadOnlyList<MemberTurnUsageView> Items { get; init; }
    public string? NextCursor { get; init; }
    public required int TotalCount { get; init; }
}
