namespace HarnessHub.Domain;

/// <summary>Team-owned MCP connection definition, without credential values or receiver bindings.</summary>
public sealed class SharedMcp
{
    private SharedMcp() { }

    public Guid Id { get; private set; }
    public Guid TeamId { get; private set; }
    public int Version { get; private set; }
    public string DisplayName { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public bool Enabled { get; private set; } = true;
    public string ConfigurationJson { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public static SharedMcp Create(Guid id, Guid teamId, string displayName, string? description, string configurationJson, DateTimeOffset now, bool enabled = true) =>
        new() { Id = id, TeamId = teamId, Version = 1, DisplayName = displayName, Description = description,
            Enabled = enabled, ConfigurationJson = configurationJson, CreatedAt = now, UpdatedAt = now };

    public void Update(string displayName, string? description, string configurationJson, DateTimeOffset now)
    {
        Version = checked(Version + 1);
        DisplayName = displayName;
        Description = description;
        ConfigurationJson = configurationJson;
        UpdatedAt = now;
    }

    public void SetEnabled(bool enabled, DateTimeOffset now)
    {
        Version = checked(Version + 1);
        Enabled = enabled;
        UpdatedAt = now;
    }

    public void Delete(DateTimeOffset now)
    {
        Version = checked(Version + 1);
        Enabled = false;
        DeletedAt = now;
        UpdatedAt = now;
    }
}
