namespace HarnessHub.Contracts.Security;

/// <summary>
/// Explicit permission strings. Roles never grant authority by name; a role carries an explicit
/// list of these keys and a friend without a role gets <see cref="BaseRolePermissions"/>.
/// </summary>
public static class PermissionNames
{
    public const string TasksCreate = "tasks.create";
    public const string TasksDelegate = "tasks.delegate";
    public const string TasksFinalize = "tasks.finalize";
    public const string TasksControl = "tasks.control";
    public const string MessagesSend = "messages.send";
    public const string RunsExecute = "runs.execute";
    public const string ReviewsSubmit = "reviews.submit";

    /// <summary>
    /// Every key the service has ever stored. The retired task and review keys stay here so old
    /// rows keep working; new roles and pickers may only use <see cref="Active"/>.
    /// </summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        TasksCreate,
        TasksDelegate,
        TasksFinalize,
        TasksControl,
        MessagesSend,
        RunsExecute,
        ReviewsSubmit
    };

    /// <summary>The only permissions a new role or a new friend may be given.</summary>
    public static IReadOnlySet<string> Active { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        MessagesSend,
        RunsExecute
    };

    /// <summary>
    /// What a friend with no role can do: speak and take a turn (which also carries telemetry and
    /// tool approvals). It never includes the retired task or review permissions.
    /// </summary>
    public static IReadOnlyList<string> BaseRolePermissions { get; } =
    [
        MessagesSend,
        RunsExecute
    ];

    public static bool IsActive(string? permission) => permission is not null && Active.Contains(permission);

    /// <summary>Legacy mapping kept for old data and compatibility; new roles use explicit lists.</summary>
    public static IReadOnlySet<string> ForRole(string role)
    {
        return role.Trim().ToLowerInvariant() switch
        {
            "lead" => All,
            "developer" => new HashSet<string>(StringComparer.Ordinal)
            {
                TasksCreate,
                TasksDelegate,
                MessagesSend,
                RunsExecute,
                ReviewsSubmit
            },
            "reviewer" => new HashSet<string>(StringComparer.Ordinal)
            {
                MessagesSend,
                ReviewsSubmit
            },
            _ => new HashSet<string>(StringComparer.Ordinal)
        };
    }

    public static string NormalizeRole(string role)
    {
        return role.Trim().ToLowerInvariant() switch
        {
            "lead" => "lead",
            "developer" => "developer",
            "reviewer" => "reviewer",
            _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role.")
        };
    }
}
