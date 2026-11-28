namespace HarnessHub.Domain;

/// <summary>Team-owned versioned Skill bundle managed centrally by Hub; never auto-uploaded from receivers.</summary>
public sealed class SharedSkill
{
    private SharedSkill() { }

    public Guid Id { get; private set; }
    public Guid TeamId { get; private set; }
    public int Version { get; private set; }
    public bool Enabled { get; private set; } = true;
    public string DisplayName { get; private set; } = string.Empty;
    public string? Description { get; private set; }
    public string DefinitionVersion { get; private set; } = string.Empty;
    public int FileCount { get; private set; }
    public int TotalBytes { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    public static SharedSkill Create(Guid id, Guid teamId, string displayName, string? description,
        string definitionVersion, int fileCount, int totalBytes, bool enabled, DateTimeOffset now) =>
        new()
        {
            Id = id,
            TeamId = teamId,
            Version = 1,
            Enabled = enabled,
            DisplayName = displayName,
            Description = description,
            DefinitionVersion = definitionVersion,
            FileCount = fileCount,
            TotalBytes = totalBytes,
            CreatedAt = now,
            UpdatedAt = now
        };

    public void Update(string displayName, string? description, string definitionVersion, int fileCount, int totalBytes, DateTimeOffset now)
    {
        Version = checked(Version + 1);
        DisplayName = displayName;
        Description = description;
        DefinitionVersion = definitionVersion;
        FileCount = fileCount;
        TotalBytes = totalBytes;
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

/// <summary>One relative file inside a Hub-managed Skill bundle (stored outside catalog listing queries).</summary>
public sealed class SharedSkillFile
{
    private SharedSkillFile() { }

    public Guid SkillId { get; private set; }
    public string Path { get; private set; } = string.Empty;
    public string ContentBase64 { get; private set; } = string.Empty;
    public int ByteSize { get; private set; }
    public string Sha256 { get; private set; } = string.Empty;

    public static SharedSkillFile Create(Guid skillId, string path, string contentBase64, int byteSize, string sha256) =>
        new() { SkillId = skillId, Path = path, ContentBase64 = contentBase64, ByteSize = byteSize, Sha256 = sha256 };
}
