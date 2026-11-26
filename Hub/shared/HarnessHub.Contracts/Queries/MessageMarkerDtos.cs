namespace HarnessHub.Contracts.Queries;

public sealed record MessageMarkerView(
    Guid MessageId,
    Guid RootId,
    Guid? AuthorAgentId,
    DateTimeOffset CreatedAt,
    bool MentionsSelf,
    bool RepliesToSelf);

public sealed record MessageMarkerPage(IReadOnlyList<MessageMarkerView> Items, long? NextSequence)
{
    public const int MaxRoots = 48;
}
