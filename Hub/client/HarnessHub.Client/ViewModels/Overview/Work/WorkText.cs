using System.Globalization;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Client.Localization;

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
        ReceiverWorkFileChanges.Added => Loc.T("Background.0049"),
        ReceiverWorkFileChanges.Modified => Loc.T("Background.0050"),
        ReceiverWorkFileChanges.Deleted => Loc.T("Common.Delete"),
        ReceiverWorkFileChanges.Renamed => Loc.T("Background.0051"),
        _ => Loc.T("Work.0166")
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
        ReceiverWorkPlanStatuses.InProgress => Loc.T("Ui.0053"),
        ReceiverWorkPlanStatuses.Completed => Loc.T("Ui.0063"),
        ReceiverWorkPlanStatuses.Pending => Loc.T("Work.0167"),
        _ => Loc.T("Update.0057")
    };

    public static string KindLabel(string kind) => kind switch
    {
        ReceiverWorkItemKinds.Thought => Loc.T("Work.0168"),
        ReceiverWorkItemKinds.Command => Loc.T("Settings.0171"),
        ReceiverWorkItemKinds.Edit => Loc.T("Common.Edit"),
        ReceiverWorkItemKinds.Read => Loc.T("Background.0046"),
        ReceiverWorkItemKinds.Search => Loc.T("Background.0048"),
        ReceiverWorkItemKinds.Fetch => Loc.T("Work.0169"),
        _ => Loc.T("Ui.0010")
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
        ReceiverWorkItemStatuses.Running => Loc.T("Background.0027"),
        ReceiverWorkItemStatuses.Completed => Loc.T("Background.0028"),
        ReceiverWorkItemStatuses.Failed => Loc.T("Ui.0061"),
        ReceiverWorkItemStatuses.Cancelled => Loc.T("Ui.0064"),
        _ => Loc.T("Usage.0037")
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
        if (span.TotalSeconds < 5) return Loc.T("Member.0331");
        if (span.TotalMinutes < 1) return Loc.F("Work.0170", (int)span.TotalSeconds);
        if (span.TotalHours < 1) return Loc.F("Member.0332", (int)span.TotalMinutes);
        if (span.TotalDays < 1) return Loc.F("Member.0333", (int)span.TotalHours);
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
