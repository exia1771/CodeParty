using HarnessHub.Contracts.Security;

namespace HarnessHub.Client.ViewModels.Members;

/// <summary>
/// Reads the service's raw permission keys and gives the two active permissions their UI text.
/// Mirrors the service's rules only to label pickers; the service still decides every command.
/// </summary>
public static class PermissionSets
{
    /// <summary>The only permissions a role editor offers, in display order.</summary>
    public static IReadOnlyList<string> Active { get; } = PermissionNames.Active
        .OrderBy(key => key, StringComparer.Ordinal)
        .ToList();

    /// <summary>A short name for one permission ("聊天" / "执行"); retired keys say so.</summary>
    public static string Label(string permission) => permission switch
    {
        PermissionNames.MessagesSend => "聊天",
        PermissionNames.RunsExecute => "执行",
        _ => $"{permission}（已停用）"
    };

    /// <summary>The permission's row title in the role editor.</summary>
    public static string Name(string permission) => permission switch
    {
        PermissionNames.MessagesSend => "聊天发言",
        PermissionNames.RunsExecute => "执行回合",
        _ => "旧权限"
    };

    /// <summary>One sentence on what the permission allows.</summary>
    public static string Description(string permission) => permission switch
    {
        PermissionNames.MessagesSend => "在群聊和私聊里发言、提问",
        PermissionNames.RunsExecute => "执行回合、上报运行信息与处理工具审批",
        _ => "已停用的旧权限，只对历史数据生效"
    };

    /// <summary>A compact summary for a role card.</summary>
    public static string Summary(IEnumerable<string> keys)
    {
        var set = keys as ICollection<string> ?? keys.ToList();
        var parts = new List<string>();
        if (set.Contains(PermissionNames.MessagesSend)) parts.Add("聊天");
        if (set.Contains(PermissionNames.RunsExecute)) parts.Add("执行");
        if (set.Any(key => !PermissionNames.IsActive(key))) parts.Add("旧权限");
        return parts.Count == 0 ? "没有权限" : string.Join(" + ", parts);
    }

    /// <summary>The full sentence under the summary; never hides retired keys.</summary>
    public static string Detail(IEnumerable<string> keys)
    {
        var set = keys as ICollection<string> ?? keys.ToList();
        var descriptions = Active
            .Where(set.Contains)
            .Select(Description)
            .ToList();
        var hasRetired = set.Any(key => !PermissionNames.IsActive(key));
        if (hasRetired)
        {
            descriptions.Add("另含已停用的旧权限");
        }

        return descriptions.Count == 0 ? "这个角色不授予任何权限。" : string.Join("；", descriptions) + "。";
    }

    public static bool HasRetired(IEnumerable<string> keys) => keys.Any(key => !PermissionNames.IsActive(key));

    /// <summary>Owner / delegate / handoff target: can do the work or coordinate it.</summary>
    public static bool CanOwnTasks(IReadOnlyCollection<string> keys) =>
        keys.Any(key => key is PermissionNames.RunsExecute or PermissionNames.TasksCreate or PermissionNames.TasksDelegate
            or PermissionNames.TasksControl or PermissionNames.TasksFinalize);

    public static bool CanReview(IReadOnlyCollection<string> keys) => keys.Contains(PermissionNames.ReviewsSubmit);

    /// <summary>Structured questions release the task, so the target must be able to act on it.</summary>
    public static bool CanAnswerStructured(IReadOnlyCollection<string> keys) =>
        keys.Contains(PermissionNames.RunsExecute) || keys.Contains(PermissionNames.TasksControl);

    public static bool SameSet(IReadOnlyCollection<string> left, IReadOnlyCollection<string> right) =>
        left.Count == right.Count && left.All(right.Contains);

    /// <summary>Compatibility for the friend profile: a readable name for the current permission set.</summary>
    public static string? PresetName(IReadOnlyCollection<string> keys) => Summary(keys);
}
