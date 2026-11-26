namespace HarnessHub.Contracts.Security;

/// <summary>
/// Legacy permission presets kept only for old data / migration compatibility. New roles carry an
/// explicit permission list (<see cref="PermissionNames.Active"/>) and never pick a preset.
/// </summary>
public static class PermissionPresets
{
    /// <summary>Speak in groups only (legacy).</summary>
    public const string Chat = "chat";

    /// <summary>Speak and submit formal reviews (legacy reviewer default).</summary>
    public const string ChatReview = "chat_review";

    /// <summary>Organize, execute and review (legacy developer default).</summary>
    public const string Collaborate = "collaborate";

    /// <summary>Everything, including the retired task controls (legacy lead default).</summary>
    public const string Full = "full";

    public static IReadOnlyList<string> All { get; } = [Chat, ChatReview, Collaborate, Full];

    public static bool IsKnown(string? preset) => preset is not null && All.Contains(preset, StringComparer.Ordinal);

    public static IReadOnlySet<string> Permissions(string preset) => preset switch
    {
        Chat => new HashSet<string>(StringComparer.Ordinal) { PermissionNames.MessagesSend },
        ChatReview => PermissionNames.ForRole("reviewer"),
        Collaborate => PermissionNames.ForRole("developer"),
        Full => PermissionNames.ForRole("lead"),
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unknown permission preset.")
    };

    /// <summary>The fixed preset of a built-in role key; null for any other key.</summary>
    public static string? ForBuiltInRole(string roleKey) => roleKey switch
    {
        "lead" => Full,
        "developer" => Collaborate,
        "reviewer" => ChatReview,
        _ => null
    };
}
