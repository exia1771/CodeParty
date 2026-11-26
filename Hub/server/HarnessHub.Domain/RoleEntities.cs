namespace HarnessHub.Domain;

/// <summary>
/// A team role (docs/contracts/team-roles.md §1): display name, a prompt for the friends'
/// Harnesses and an explicit permission list. Agents keep the <see cref="RoleKey"/> in
/// <c>agents.role</c>; the empty key means 无角色. Permission keys are validated by the
/// application layer.
/// </summary>
public sealed class TeamRole
{
    public const int MaxDisplayNameLength = 16;
    public const int MaxPromptLength = 4000;
    public const int MaxPermissionsJsonLength = 2000;
    public const string CustomKeyPrefix = "custom-";

    private TeamRole()
    {
    }

    public Guid TeamId { get; private set; }

    public string RoleKey { get; private set; } = string.Empty;

    public string DisplayName { get; private set; } = string.Empty;

    public string Prompt { get; private set; } = string.Empty;

    /// <summary>Stored as a JSON string list in <c>team_roles.permissions</c>.</summary>
    public List<string> Permissions { get; private set; } = new();

    public int Version { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static TeamRole Create(
        Guid teamId,
        string roleKey,
        string displayName,
        string prompt,
        IEnumerable<string> permissions,
        DateTimeOffset now)
    {
        return new TeamRole
        {
            TeamId = teamId,
            RoleKey = roleKey,
            DisplayName = displayName,
            Prompt = prompt,
            Permissions = permissions.Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal).ToList(),
            Version = 1,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    /// <summary>
    /// Applies supplied fields; null keeps a field. The version and update time change once per
    /// call that actually changes something.
    /// </summary>
    public bool Update(string? displayName, string? prompt, IReadOnlyList<string>? permissions, DateTimeOffset now)
    {
        var changed = false;
        if (displayName is not null && !string.Equals(displayName, DisplayName, StringComparison.Ordinal))
        {
            DisplayName = displayName;
            changed = true;
        }

        if (prompt is not null && !string.Equals(prompt, Prompt, StringComparison.Ordinal))
        {
            Prompt = prompt;
            changed = true;
        }

        if (permissions is not null &&
            !Permissions.SequenceEqual(permissions, StringComparer.Ordinal))
        {
            Permissions = permissions.Distinct(StringComparer.Ordinal).OrderBy(item => item, StringComparer.Ordinal).ToList();
            changed = true;
        }

        if (changed)
        {
            Version++;
            UpdatedAt = now;
        }

        return changed;
    }
}
