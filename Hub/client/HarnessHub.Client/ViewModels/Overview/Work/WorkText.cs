using System.Globalization;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Overview.Work;

/// <summary>Labels and number formats of the session work panel (receiver-work.md). Unknown is always "--", never 0.</summary>
public static class WorkText
{
    public const string Unknown = "--";

    public static string AddedLines(int? value) => value is { } known ? "+" + Presentation.MetricText.Readable(known) : Unknown;

    /// <summary>U+2212 minus, so "−15" lines up with "+32" in tabular digits.</summary>
    public static string RemovedLines(int? value) => value is { } known ? "−" + Presentation.MetricText.Readable(known) : Unknown;

    public static string ChangeLabel(string change) => change switch
    {
        ReceiverWorkFileChanges.Added => "新增",
        ReceiverWorkFileChanges.Modified => "修改",
        ReceiverWorkFileChanges.Deleted => "删除",
        ReceiverWorkFileChanges.Renamed => "重命名",
        _ => "改动"
    };

    /// <summary>Same letters as source control views; the badge never relies on its colour alone.</summary>
    public static string ChangeLetter(string change) => change switch
    {
        ReceiverWorkFileChanges.Added => "A",
        ReceiverWorkFileChanges.Modified => "M",
        ReceiverWorkFileChanges.Deleted => "D",
        ReceiverWorkFileChanges.Renamed => "R",
        _ => "?"
    };

    public static string PlanStatusLabel(string status) => status switch
    {
        ReceiverWorkPlanStatuses.InProgress => "进行中",
        ReceiverWorkPlanStatuses.Completed => "已完成",
        ReceiverWorkPlanStatuses.Pending => "待办",
        _ => "未知"
    };

    public static string KindLabel(string kind) => kind switch
    {
        ReceiverWorkItemKinds.Thought => "思考",
        ReceiverWorkItemKinds.Command => "命令",
        ReceiverWorkItemKinds.Edit => "编辑",
        ReceiverWorkItemKinds.Read => "读取",
        ReceiverWorkItemKinds.Search => "搜索",
        ReceiverWorkItemKinds.Fetch => "抓取",
        _ => "工具"
    };

    /// <summary><see cref="Controls.HubIcon"/> shape per activity kind.</summary>
    public static string KindIcon(string kind) => kind switch
    {
        ReceiverWorkItemKinds.Thought => "Sparkle",
        ReceiverWorkItemKinds.Command => "Terminal",
        ReceiverWorkItemKinds.Edit => "Edit",
        ReceiverWorkItemKinds.Read => "File",
        ReceiverWorkItemKinds.Search => "Search",
        ReceiverWorkItemKinds.Fetch => "Globe",
        _ => "Extensions"
    };

    public static string ItemStatusLabel(string status) => status switch
    {
        ReceiverWorkItemStatuses.Running => "运行中",
        ReceiverWorkItemStatuses.Completed => "完成",
        ReceiverWorkItemStatuses.Failed => "失败",
        ReceiverWorkItemStatuses.Cancelled => "已取消",
        _ => "状态未知"
    };

    public static string ItemStatusIcon(string status) => status switch
    {
        ReceiverWorkItemStatuses.Running => "Activity",
        ReceiverWorkItemStatuses.Completed => "Check",
        ReceiverWorkItemStatuses.Failed => "Close",
        ReceiverWorkItemStatuses.Cancelled => "Cancel",
        _ => "Question"
    };

    /// <summary>Compact duration: 0.4s, 12s, 3m 05s, 1h 02m.</summary>
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalSeconds < 10) return span.TotalSeconds.ToString(span.TotalSeconds < 1 ? "0.0" : "0.#", CultureInfo.InvariantCulture) + "s";
        if (span.TotalMinutes < 1) return ((int)span.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes}m {span.Seconds:00}s";
        return $"{(int)span.TotalHours}h {span.Minutes:00}m";
    }

    /// <summary>Offset of an activity from its step's start: +0:42, +12:03, +1:02:03.</summary>
    public static string Offset(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"+{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"+{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    /// <summary>Local wall-clock time; the date is added when it is not today.</summary>
    public static string Clock(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        return local.Date == now.ToLocalTime().Date
            ? local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    public static string FullTime(DateTimeOffset at) => at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>"刚刚 / 12 秒前 / 3 分钟前 / 2 小时前 / MM-dd HH:mm".</summary>
    public static string Ago(DateTimeOffset at, DateTimeOffset now)
    {
        var span = now - at;
        if (span.TotalSeconds < 5) return "刚刚";
        if (span.TotalMinutes < 1) return $"{(int)span.TotalSeconds} 秒前";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} 分钟前";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} 小时前";
        return at.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>Splits a workspace-relative or native path on either separator.</summary>
    public static (string Name, string Directory) SplitPath(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        return cut < 0 ? (trimmed, string.Empty) : (trimmed[(cut + 1)..], trimmed[..cut]);
    }
}
