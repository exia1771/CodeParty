using System.Globalization;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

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
        ReceiverWorkItemStatuses.Running => Loc.T("Background.0027"),
        ReceiverWorkItemStatuses.Completed => Loc.T("Background.0028"),
        ReceiverWorkItemStatuses.Failed => Loc.T("Ui.0061"),
        ReceiverWorkItemStatuses.Cancelled => Loc.T("Ui.0064"),
        Unconfirmed => Loc.T("Background.0029"),
        _ => Loc.T("Usage.0037")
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
        ReceiverBackgroundTaskKinds.Subagent => Loc.T("Background.0030"),
        ReceiverBackgroundTaskKinds.Command => Loc.T("Background.0031"),
        _ => Loc.T("Background.0032")
    };

    /// <summary>Normalised kind key for the views (unknown kinds render as "other").</summary>
    public static string KindKey(string kind) => kind is ReceiverBackgroundTaskKinds.Subagent or ReceiverBackgroundTaskKinds.Command
        ? kind : ReceiverBackgroundTaskKinds.Other;

    /// <summary>"小岚的帮手" / "小岚 · 后台命令": ownership is always explicit.</summary>
    public static string OwnerLine(string kind, string owner) => kind switch
    {
        ReceiverBackgroundTaskKinds.Subagent => Loc.F("Background.0033", owner),
        ReceiverBackgroundTaskKinds.Command => Loc.F("Background.0034", owner),
        _ => Loc.F("Background.0035", owner)
    };

    public static string Title(string kind, string? title, string? detail, string? agentLabel = null, string? titleKey = null)
    {
        if (!string.IsNullOrWhiteSpace(titleKey))
        {
            var localizedKey = titleKey.Trim() switch
            {
                "background_subagent" => Loc.T("Background.Sys.Subagent"),
                "background_command" => Loc.T("Background.Sys.Command"),
                _ => null
            };
            if (localizedKey is not null) return localizedKey;
        }

        if (FirstLine(title) is { } named)
        {
            if (kind == ReceiverBackgroundTaskKinds.Subagent && named is "后台子代理" or "Background subagent")
                return Loc.T("Background.Sys.Subagent");
            if (kind == ReceiverBackgroundTaskKinds.Command && named is "后台命令" or "Background command")
                return Loc.T("Background.Sys.Command");
            return named;
        }

        return kind switch
        {
            ReceiverBackgroundTaskKinds.Subagent => HelperName(agentLabel) ?? Loc.T("Background.0036"),
            ReceiverBackgroundTaskKinds.Command => FirstLine(detail) ?? Loc.T("Background.0031"),
            _ => FirstLine(detail) ?? Loc.T("Background.0032")
        };
    }

    private static readonly Dictionary<string, string> LegacyApprovalReasonToKey = new(StringComparer.Ordinal)
    {
        ["会话权限策略已切换，旧审批已取消"] = "permission_mode_changed",
        ["Session permission policy changed; previous approval was cancelled."] = "permission_mode_changed",
        ["后台子代理正在等待用户审批工具操作"] = "awaiting_user",
        ["Background subagent is waiting for tool approval."] = "awaiting_user",
        ["后台子代理工具操作已获批准"] = "approved",
        ["Background subagent tool operation was approved."] = "approved",
        ["后台子代理工具操作未获批准"] = "permission_denied",
        ["Background subagent tool operation was denied."] = "permission_denied",
        ["用户拒绝了后台子代理的这次工具操作"] = "user_rejected",
        ["User rejected this background subagent tool operation."] = "user_rejected",
        ["后台子代理工具审批已超时，本次操作未执行"] = "approval_timeout",
        ["Background subagent tool approval timed out; action was not executed."] = "approval_timeout",
        ["后台子代理工具审批卡已关闭"] = "approval_closed",
        ["Background subagent tool approval card was closed."] = "approval_closed",
        ["无法提供可核实的工具审查内容，本次操作未执行"] = "review_unavailable",
        ["Could not provide verifiable tool review details; action was not executed."] = "review_unavailable",
        ["工具审查内容超出审批卡限制，本次操作未执行"] = "review_too_long",
        ["Tool review exceeds approval card limits; action was not executed."] = "review_too_long",
        ["批准的新建文件目标已存在，本次操作未覆盖文件"] = "new_file_exists",
        ["Approved target file already exists; existing file was not overwritten."] = "new_file_exists",
        ["后台子代理当前没有可用于公开消息或附件的回合，等待接收端唤醒后汇报"] = "no_active_action",
        ["Background subagent has no active turn to post public messages or attachments; waiting for receiver wakeup to report."] = "no_active_action",
        ["工具审批未通过服务端校验，本次操作未执行"] = "approval_validation_failed",
        ["Tool approval failed Hub server validation; action was not executed."] = "approval_validation_failed",
        ["工具审批通道失败，本次操作未执行"] = "approval_failed",
        ["Tool approval channel failed; action was not executed."] = "approval_failed",
        ["接收端已取消这次工具审批"] = "approval_cancelled",
        ["Receiver cancelled this tool approval."] = "approval_cancelled",
        ["原生端撤销了这次工具审批请求"] = "native_request_aborted",
        ["Native runtime aborted this tool approval request."] = "native_request_aborted",
        ["原生工具审批请求已失效"] = "native_request_expired",
        ["Native tool approval request expired."] = "native_request_expired",
        ["主回合已结束，这次主线程审批已失效"] = "turn_ended",
        ["Main turn ended; this main-thread approval expired."] = "turn_ended",
        ["原生会话当前不可用于审批"] = "session_unavailable",
        ["Native session is unavailable for approval."] = "session_unavailable",
        ["原生会话身份或代次已变化，旧审批已取消"] = "session_changed",
        ["Native session identity or generation changed; previous approval was cancelled."] = "session_changed",
        ["原生会话已关闭，旧审批已取消"] = "session_closed",
        ["Native session closed; previous approval was cancelled."] = "session_closed",
        ["原生会话已挂起，旧审批已取消"] = "session_suspended",
        ["Native session suspended; previous approval was cancelled."] = "session_suspended",
        ["接收端已停止，旧审批已取消"] = "receiver_stopped",
        ["Receiver stopped; previous approval was cancelled."] = "receiver_stopped",
        ["原生会话进程已退出，旧审批已取消"] = "process_exited",
        ["Native session process exited; previous approval was cancelled."] = "process_exited",
        ["接收端租约已失效，旧审批已取消"] = "lease_expired",
        ["Receiver lease expired; previous approval was cancelled."] = "lease_expired",
        ["原生工具权限已撤销，旧审批已取消"] = "permission_revoked",
        ["Native tool permission was revoked; previous approval was cancelled."] = "permission_revoked",
        ["主回合操作范围已变化，旧审批已取消"] = "operation_changed",
        ["Main turn operation scope changed; previous approval was cancelled."] = "operation_changed",
        ["已收到用户停止指令，工具审批已取消"] = "user_stop",
        ["User stop received; tool approval was cancelled."] = "user_stop"
    };

    private static readonly HashSet<string> KnownApprovalReasonKeys = new(LegacyApprovalReasonToKey.Values, StringComparer.Ordinal);

    public static string? LatestActivity(string? latestActivity, string? latestActivityKey)
    {
        if (!string.IsNullOrWhiteSpace(latestActivityKey))
        {
            var key = latestActivityKey.Trim();
            if (KnownApprovalReasonKeys.Contains(key))
            {
                return Loc.T("Background.Reason." + key);
            }
        }

        if (FirstLine(latestActivity) is not { } line) return null;
        return LegacyApprovalReasonToKey.TryGetValue(line, out var matchedKey)
            ? Loc.T("Background.Reason." + matchedKey)
            : line;
    }

    public static string? Result(string? result, string? resultKey)
    {
        if (!string.IsNullOrWhiteSpace(resultKey))
        {
            var key = resultKey.Trim();
            if (key == "native_command_cancelled")
            {
                return Loc.T("Background.Result.NativeCommandCancelled");
            }
            if (KnownApprovalReasonKeys.Contains(key))
            {
                return Loc.T("Background.Reason." + key);
            }
        }

        if (string.IsNullOrEmpty(result)) return null;
        var trimmed = result.Trim();
        if (trimmed is "原生后台命令已取消" or "Native background command cancelled")
        {
            return Loc.T("Background.Result.NativeCommandCancelled");
        }
        return result;
    }

    public static string Times(DateTimeOffset startedAt, DateTimeOffset? endedAt, string statusKey)
    {
        var ended = endedAt is { } end ? FullTime(end)
            : statusKey == ReceiverWorkItemStatuses.Running ? Loc.T("Background.0005") : Loc.T("Background.0006");
        return $"{FullTime(startedAt)} → {ended}";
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
        ReceiverBackgroundTaskKinds.Subagent => Loc.T("Background.0037"),
        ReceiverBackgroundTaskKinds.Command => Loc.T("Settings.0171"),
        _ => Loc.T("Chat.0047")
    };

    public static string FieldLabel(string field) => field switch
    {
        BackgroundTaskSearchFields.Title => Loc.T("Background.0038"),
        BackgroundTaskSearchFields.Detail => Loc.T("Background.0039"),
        BackgroundTaskSearchFields.Result => Loc.T("Background.0040"),
        BackgroundTaskSearchFields.LatestActivity => Loc.T("Background.0041"),
        BackgroundTaskSearchFields.AgentLabel => Loc.T("Background.0042"),
        _ => Loc.T("Background.0043")
    };

    /// <summary>"12 次操作"; null when the harness did not report it (never "0 次" for unknown).</summary>
    public static string? Activity(int? count) => count is { } known ? Loc.F("Background.0044", Presentation.MetricText.Readable(known)) : null;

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
        ReceiverBackgroundTaskKinds.Subagent => Loc.T("Background.0030"),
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
        exitCode is { } code ? Loc.T("Background.0045") + code.ToString(CultureInfo.InvariantCulture) : null;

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
            "read" => Loc.T("Background.0046"),
            "list" => Loc.T("Background.0047"),
            "search" => Loc.T("Background.0048"),
            "added" => Loc.T("Background.0049"),
            "modified" => Loc.T("Background.0050"),
            "deleted" => Loc.T("Common.Delete"),
            "renamed" => Loc.T("Background.0051"),
            _ => Loc.T("Background.0052")
        }
        : kindKey switch
        {
            "read" => Loc.T("Background.0053"),
            "list" => Loc.T("Background.0054"),
            "search" => Loc.T("Background.0055"),
            "added" => Loc.T("Background.0056"),
            "modified" => Loc.T("Background.0057"),
            "deleted" => Loc.T("Background.0058"),
            "renamed" => Loc.T("Background.0059"),
            _ => Loc.T("Background.0060")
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
