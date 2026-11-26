namespace HarnessHub.Domain;

/// <summary>
/// A Hub-side request to add one local SKILL.md on a receiver machine. The Hub stores only the
/// requested path and optional labels; it never reads or writes the receiver's file. Status starts
/// pending and only a receiver report may advance it.
/// </summary>
public sealed class ReceiverSkillRequest
{
    public const int MaxPathLength = 4096;
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 1000;
    public const int MaxErrorLength = 2000;

    private ReceiverSkillRequest() { }

    public Guid Id { get; private set; }
    public Guid ConnectorId { get; private set; }
    public string Path { get; private set; } = string.Empty;
    public string? DisplayName { get; private set; }
    public string? Description { get; private set; }
    public string Status { get; private set; } = "pending";
    public string? Error { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public static ReceiverSkillRequest Create(Guid connectorId, string path, string? displayName, string? description, DateTimeOffset now) =>
        new()
        {
            Id = Guid.NewGuid(),
            ConnectorId = connectorId,
            Path = path,
            DisplayName = displayName,
            Description = description,
            Status = "pending",
            CreatedAt = now,
            UpdatedAt = now
        };

    /// <summary>
    /// Records a receiver-side result from the authenticated receiver control channel. Only a
    /// receiver may advance a request; the Hub itself never marks one saved or imported.
    /// </summary>
    public void Report(string status, string? error, DateTimeOffset now)
    {
        if (status is not ("saved" or "failed" or "unsupported"))
        {
            throw new ArgumentOutOfRangeException(nameof(status));
        }

        Status = status;
        Error = error;
        UpdatedAt = now;
    }
}
