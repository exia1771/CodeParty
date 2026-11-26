using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Security;
using HarnessHub.Domain;

namespace HarnessHub.Application.Roles;

/// <summary>
/// Team roles (docs/contracts/team-roles.md): field rules, explicit permissions and role
/// resolution for every path that gives a friend a role. A team starts with no roles; a role is
/// valid only if the team defines it, and the empty key is the savable 无角色 state.
/// </summary>
public static class TeamRoleRules
{
    /// <summary>
    /// The team's role with this key, tracked by the session; null for null/empty (无角色);
    /// otherwise VALIDATION_ERROR on <c>role</c> when the team does not define it.
    /// </summary>
    public static TeamRole? Resolve(IDataSession session, Guid teamId, string? roleKey)
    {
        if (string.IsNullOrEmpty(roleKey))
        {
            return null;
        }

        return session.Query<TeamRole>().SingleOrDefault(item => item.TeamId == teamId && item.RoleKey == roleKey)
            ?? throw Fail.Validation("role must be one of the team's roles, or empty for no role.", "role");
    }

    /// <summary>
    /// The permissions a friend gets from a role when no explicit list is supplied. A friend with
    /// no role gets <see cref="PermissionNames.BaseRolePermissions"/>; a role carries its own list.
    /// </summary>
    public static IReadOnlyList<string> DefaultPermissions(TeamRole? role)
    {
        var permissions = role is null ? PermissionNames.BaseRolePermissions : role.Permissions;
        return permissions.OrderBy(item => item, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Role key → current display name for one team, read in one query.</summary>
    public static Dictionary<string, string> DisplayNames(IDataSession session, Guid teamId)
    {
        return session.QueryNoTracking<TeamRole>()
            .Where(item => item.TeamId == teamId)
            .Select(item => new { item.RoleKey, item.DisplayName })
            .ToList()
            .ToDictionary(item => item.RoleKey, item => item.DisplayName, StringComparer.Ordinal);
    }

    public static string? DisplayName(IDataSession session, Guid teamId, string roleKey)
    {
        if (string.IsNullOrEmpty(roleKey))
        {
            return null;
        }

        return session.QueryNoTracking<TeamRole>()
            .Where(item => item.TeamId == teamId && item.RoleKey == roleKey)
            .Select(item => item.DisplayName)
            .SingleOrDefault();
    }

    /// <summary>Trimmed, 1–16 characters, no control characters.</summary>
    public static string ValidateDisplayName(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Length > TeamRole.MaxDisplayNameLength ||
            trimmed.Any(char.IsControl))
        {
            throw Fail.Validation(
                $"display_name must be 1-{TeamRole.MaxDisplayNameLength} characters without control characters.",
                "display_name");
        }

        return trimmed;
    }

    /// <summary>
    /// Up to 4000 characters, kept as written. Line breaks (\n, and the \r of Windows line ends)
    /// and tabs are allowed; any other control character is rejected.
    /// </summary>
    public static string ValidatePrompt(string? value)
    {
        if (value is null ||
            value.Length > TeamRole.MaxPromptLength ||
            value.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
        {
            throw Fail.Validation(
                $"prompt must be at most {TeamRole.MaxPromptLength} characters; only line breaks and tabs may be control characters.",
                "prompt");
        }

        return value;
    }

    /// <summary>
    /// Explicit role permissions: only active keys, no duplicates, ordinal-sorted. An empty list is
    /// allowed (a role that grants nothing); retired tasks/reviews keys are rejected.
    /// </summary>
    public static IReadOnlyList<string> ValidatePermissions(IReadOnlyList<string>? permissions)
    {
        if (permissions is null)
        {
            throw Fail.Validation("permissions is required.", "permissions");
        }

        if (permissions.Distinct(StringComparer.Ordinal).Count() != permissions.Count)
        {
            throw Fail.Validation("permissions must not contain duplicates.", "permissions");
        }

        if (permissions.Any(item => item is null || !PermissionNames.IsActive(item)))
        {
            var active = string.Join(", ", PermissionNames.Active.OrderBy(item => item, StringComparer.Ordinal));
            throw Fail.Validation($"permissions must be active keys: {active}.", "permissions");
        }

        return permissions.OrderBy(item => item, StringComparer.Ordinal).ToArray();
    }

    public static string NewCustomKey() => TeamRole.CustomKeyPrefix + Guid.NewGuid().ToString("N")[..8];
}
