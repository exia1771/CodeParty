using System.Globalization;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Background;

/// <summary>
/// Labels of 后台任务 (receiver-background-tasks.md). Helpers belong to a friend ("小岚的帮手"), they are never group
/// members; a last-known "running" is never shown as running; unknown counts and durations are never shown as 0.
/// </summary>
public static class BackgroundTaskText
{
    /// <summary>Status keys used by the views: the contract statuses plus "unconfirmed" (a non-live running record).</summary>
    public const string Unconfirmed = "unconfirmed";

    public static string StatusKey(string status, bool live) => status switch
    {
        ReceiverWorkItemStatuses.Running => live ? ReceiverWorkItemStatuses.Running : Unconfirmed,
        ReceiverWorkItemStatuses.Completed or ReceiverWorkItemStatuses.Failed or ReceiverWorkItemStatuses.Cancelled => status,
        _ => ReceiverWorkItemStatuses.Unknown
    };

    public static string StatusLabel(string key) => key switch
    {
        ReceiverWorkItemStatuses.Running => "运行中",
        ReceiverWorkItemStatuses.Completed => "完成",
        ReceiverWorkItemStatuses.Failed => "失败",
        ReceiverWorkItemStatuses.Cancelled => "已取消",
        Unconfirmed => "状态未确认",
        _ => "状态未知"
    };

    public static string StatusIcon(string key) => key switch
    {
        ReceiverWorkItemStatuses.Running => "Activity",
        ReceiverWorkItemStatuses.Completed => "Check",
        ReceiverWorkItemStatuses.Failed => "Close",
        ReceiverWorkItemStatuses.Cancelled => "Cancel",
        _ => "Question"
    };

    public static string KindIcon(string kind) => kind switch
    {
        ReceiverBackgroundTaskKinds.Subagent => "Sparkle",
        ReceiverBackgroundTaskKinds.Command => "Terminal",
        _ => "Activity"
    };

    public static string KindLabel(string kind) => kind switch
    {
        ReceiverBackgroundTaskKinds.Subagent => "帮手",
        ReceiverBackgroundTaskKinds.Command => "后台命令",
        _ => "后台任务"
    };

    /// <summary>Normalised kind key for the views (unknown kinds render as "other").</summary>
    public static string KindKey(string kind) => kind is ReceiverBackgroundTaskKinds.Subagent or ReceiverBackgroundTaskKinds.Command
        ? kind : ReceiverBackgroundTaskKinds.Other;

    /// <summary>"小岚的帮手" / "小岚 · 后台命令": ownership is always explicit.</summary>
    public static string OwnerLine(string kind, string owner) => kind switch
    {
        ReceiverBackgroundTaskKinds.Subagent => $"{owner}的帮手",
        ReceiverBackgroundTaskKinds.Command => $"{owner} · 后台命令",
        _ => $"{owner} · 后台任务"
    };

    public static string Title(string kind, string? title, string? detail, string? agentLabel = null)
    {
        if (FirstLine(title) is { } named) return named;
        return kind switch
        {
            ReceiverBackgroundTaskKinds.Subagent => HelperName(agentLabel) ?? "未命名的帮手",
            ReceiverBackgroundTaskKinds.Command => FirstLine(detail) ?? "后台命令",
            _ => FirstLine(detail) ?? "后台任务"
        };
    }

    // Codex reports named helper paths in agent_label even when no spawn prompt/title is available.
    // Keep the full path in the existing label chip, and show its task name in the card heading.
    private static string? HelperName(string? agentLabel)
    {
        var name = FirstLine(agentLabel);
        if (name is null) return null;
        var slash = name.LastIndexOf('/');
        return name.StartsWith("/root/", StringComparison.Ordinal) && slash < name.Length - 1
            ? name[(slash + 1)..] : name;
    }

    public static string DetailLabel(string kind) => kind switch
    {
        ReceiverBackgroundTaskKinds.Subagent => "交给帮手的说明",
        ReceiverBackgroundTaskKinds.Command => "命令",
        _ => "详情"
    };

    public static string FieldLabel(string field) => field switch
    {
        BackgroundTaskSearchFields.Title => "标题",
        BackgroundTaskSearchFields.Detail => "说明 / 命令",
        BackgroundTaskSearchFields.Result => "结果",
        BackgroundTaskSearchFields.LatestActivity => "最近活动",
        BackgroundTaskSearchFields.AgentLabel => "帮手类型",
        _ => "记录"
    };

    /// <summary>"12 次操作"; null when the harness did not report it (never "0 次" for unknown).</summary>
    public static string? Activity(int? count) => count is { } known ? $"{Presentation.MetricText.Readable(known)} 次操作" : null;

    /// <summary>Stopwatch style: 0:42, 3:12, 1:02:03.</summary>
    public static string Clock(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    public static string FullTime(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Time of day when today, else month-day + time.</summary>
    public static string ShortTime(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Local time with seconds for subagent tool operations (HH:mm:ss when today, else MM-dd HH:mm:ss).</summary>
    public static string OperationTime(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Maps a native tool name to a conservative human-readable activity category (matching <see cref="WorkText"/>).
    /// Never invents a summary, target path, or command text from the tool name.
    /// </summary>
    public static string OperationCategoryKey(string? tool)
    {
        if (string.IsNullOrWhiteSpace(tool)) return ReceiverWorkItemKinds.Tool;
        var name = tool.Trim().ToLowerInvariant();
        if (name.Contains('.', StringComparison.Ordinal))
        {
            var lastDot = name.LastIndexOf('.');
            if (lastDot < name.Length - 1) name = name[(lastDot + 1)..];
        }

        if (name is "commandexecution" or "command_execution" or "run_command" or "exec_command" or "bash" or "shell" or "shell_command" or "terminal"
            or "powershell" or "command_status" or "send_command_input" or "write_stdin" or "exec"
            or "runcommand" or "execcommand")
        {
            return ReceiverWorkItemKinds.Command;
        }

        if (name is "filechange" or "file_change" or "edit_file" or "write_file" or "replace_file_content" or "multi_replace_file_content"
            or "write_to_file" or "apply_patch" or "patch" or "edit" or "write" or "notebook_edit"
            or "create_file" or "delete_file" or "str_replace_editor")
        {
            return ReceiverWorkItemKinds.Edit;
        }

        if (name is "imageview" or "image_view" or "read_file" or "view_file" or "view_file_outline" or "view_code_item" or "read"
            or "read_resource" or "list_dir" or "list_resources" or "ls" or "cat" or "view_file_content")
        {
            return ReceiverWorkItemKinds.Read;
        }

        if (name is "websearch" or "grep_search" or "grep" or "search_web" or "web_search" or "find_by_name"
            or "glob" or "ripgrep" or "rg" or "search" or "find_files" or "search_files")
        {
            return ReceiverWorkItemKinds.Search;
        }

        if (name is "fetch" or "web_fetch" or "webfetch" or "read_url_content" or "http_get" or "open_browser_url"
            or "read_browser_page" || name.StartsWith("browser_", StringComparison.Ordinal))
        {
            return ReceiverWorkItemKinds.Fetch;
        }

        if (name is "invoke_subagent" or "spawn_agent" or "spawnagent" or "collabagenttoolcall"
            or "agent" or "subagent" or "task" or "wait_agent" or "waitagent")
        {
            return ReceiverBackgroundTaskKinds.Subagent;
        }

        return ReceiverWorkItemKinds.Tool;
    }

    public static string OperationCategoryLabel(string? tool) => OperationCategoryKey(tool) switch
    {
        ReceiverBackgroundTaskKinds.Subagent => "帮手",
        var kind => WorkText.KindLabel(kind)
    };

    public static string OperationCategoryIcon(string? tool) => OperationCategoryKey(tool) switch
    {
        ReceiverBackgroundTaskKinds.Subagent => "Sparkle",
        var kind => WorkText.KindIcon(kind)
    };

    /// <summary>Normalised status key for a reported operation status; null when the field was not reported.</summary>
    public static string? OperationStatusKey(string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return null;
        return status.Trim().ToLowerInvariant() switch
        {
            ReceiverWorkItemStatuses.Running => ReceiverWorkItemStatuses.Running,
            ReceiverWorkItemStatuses.Completed => ReceiverWorkItemStatuses.Completed,
            ReceiverWorkItemStatuses.Failed => ReceiverWorkItemStatuses.Failed,
            ReceiverWorkItemStatuses.Cancelled => ReceiverWorkItemStatuses.Cancelled,
            _ => ReceiverWorkItemStatuses.Unknown
        };
    }

    public static string? OperationStatusLabel(string? statusKey) =>
        statusKey is null ? null : WorkText.ItemStatusLabel(statusKey);

    public static string? OperationStatusIcon(string? statusKey) =>
        statusKey is null ? null : WorkText.ItemStatusIcon(statusKey);

    public static string? OperationDuration(long? durationMs) =>
        durationMs is { } ms ? WorkText.Duration(TimeSpan.FromMilliseconds(Math.Max(0, ms))) : null;

    public static string? OperationExitCode(int? exitCode) =>
        exitCode is { } code ? "退出码 " + code.ToString(CultureInfo.InvariantCulture) : null;

    /// <summary>Normalised file-target kind key from <c>ReceiverBackgroundTaskOperationFile.Kind</c>.</summary>
    public static string OperationFileKindKey(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind)) return "file";
        return kind.Trim().ToLowerInvariant() switch
        {
            "read" => "read",
            "list" => "list",
            "search" => "search",
            "added" => "added",
            "modified" => "modified",
            "deleted" => "deleted",
            "renamed" => "renamed",
            _ => "file"
        };
    }

    /// <summary>
    /// Honest file label: when the operation is NOT confirmed completed (e.g. tool-call only / running / failed /
    /// cancelled / status omitted), files are always described as operation targets ("目标 · …") and never as
    /// completed mutations such as "已修改".
    /// </summary>
    public static string OperationFileKindLabel(string kindKey, bool confirmedCompleted) => confirmedCompleted
        ? kindKey switch
        {
            "read" => "读取",
            "list" => "列目录",
            "search" => "搜索",
            "added" => "新增",
            "modified" => "修改",
            "deleted" => "删除",
            "renamed" => "重命名",
            _ => "文件"
        }
        : kindKey switch
        {
            "read" => "目标 · 读取",
            "list" => "目标 · 列目录",
            "search" => "目标 · 搜索",
            "added" => "目标 · 新增",
            "modified" => "目标 · 修改",
            "deleted" => "目标 · 删除",
            "renamed" => "目标 · 重命名",
            _ => "目标文件"
        };

    public static string OperationFilePathText(string path, string? previousPath) =>
        previousPath is null ? path : $"{previousPath} → {path}";

    public static string? OperationAddedLines(int? value) =>
        value is { } count ? "+" + Presentation.MetricText.Readable(Math.Max(0, count)) : null;

    public static string? OperationRemovedLines(int? value) =>
        value is { } count ? "−" + Presentation.MetricText.Readable(Math.Max(0, count)) : null;

    public static string? FirstLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        var cut = trimmed.IndexOfAny(['\r', '\n']);
        var line = (cut < 0 ? trimmed : trimmed[..cut]).Trim();
        return line.Length == 0 ? null : line.Length > 160 ? line[..160] + "…" : line;
    }
}
