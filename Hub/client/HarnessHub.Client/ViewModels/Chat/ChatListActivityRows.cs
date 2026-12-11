using HarnessHub.Client.Localization;
using HarnessHub.Client.ViewModels.Background;
using HarnessHub.Client.ViewModels.Overview.Work;
using HarnessHub.Contracts.Receivers;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// A phase header in the list, backed by the authoritative SessionTask. The title, range, step counts
/// and duration all come from that task; inferred tasks keep their label and no duration is invented.
/// </summary>
public sealed class ChatListPhaseRowViewModel(SessionTaskViewModel task)
{
    public SessionTaskViewModel Task { get; } = task;

    public Guid TaskId => Task.TaskId;

    public DateTimeOffset StartedAt => Task.StartedAt;

    public string Title => Task.Title;

    public string TimeText => Task.EndedAt is { } ended
        ? $"{Task.StartedAt.ToLocalTime():HH:mm}–{ended.ToLocalTime():HH:mm}"
        : Loc.F("Chat.List.PhaseFrom", Task.StartedAt.ToLocalTime().ToString("HH:mm"));

    public string OriginText => Task.OriginLabel;

    public bool IsInferred => Task.IsInferred;

    public bool IsActive => Task.IsActive;

    public string IconKind => IsActive ? "Play" : "Check";

    public string? StepsText => Task.HasSteps ? Task.StepsText : null;

    public bool HasSteps => Task.HasSteps;

    public string? DurationText => Task.DurationText;

    public bool HasDuration => Task.DurationText is not null;

    public string AccessibleText => Loc.F("Chat.List.PhaseAccessible", Title, TimeText, OriginText);
}

/// <summary>
/// A background command / subagent row. It wraps the existing authoritative card so status, owner,
/// times and the existing detail fields are not copied into a second model.
/// </summary>
public sealed class ChatListBackgroundRowViewModel(BackgroundTaskItemViewModel item)
{
    public BackgroundTaskItemViewModel Item { get; } = item;

    public DateTimeOffset StartedAt => Item.Row.Source.Task.StartedAt;

    public string Title => Item.Title;

    public string OwnerLine => Item.OwnerLine;

    public string StatusText => Item.StatusText;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public string TimesText => Item.TimesText;

    public string KindLabel => Item.KindLabel;

    public string IconKind => Item.IsSubagent ? "People" : Item.KindIcon;

    public bool IsSubagent => Item.IsSubagent;

    public bool IsLive => Item.IsLive;

    public bool IsRunning => Item.IsLiveRunning;

    public string AccessibleText => Item.AccessibleName;
}

/// <summary>
/// A tool observation or an observed plan change from the bounded timeline contract. Summary is the
/// only display text; when it is absent the fixed subtype label is used, never a raw command or prompt.
/// </summary>
public sealed class ChatListActivityRowViewModel(TimelineActivityView view)
{
    public TimelineActivityView View { get; } = view;

    public DateTimeOffset StartedAt => View.StartedAt == default ? View.ObservedAt : View.StartedAt;

    public string TimeText => StartedAt.ToLocalTime().ToString("HH:mm");

    public bool IsPlan => string.Equals(View.Kind, "plan", StringComparison.OrdinalIgnoreCase);

    public bool IsSkill => !IsPlan && string.Equals(View.Subtype, "skill", StringComparison.OrdinalIgnoreCase);

    public bool IsTool => !IsPlan && !IsSkill;

    public string IconKind => IsPlan ? "Decision"
        : IsSkill ? "Sparkle"
        : View.Subtype switch
        {
            "command" => "Terminal",
            "edit" => "Edit",
            "read" or "search" => "Search",
            "fetch" => "Globe",
            _ => "Activity"
        };

    public string KindLabel => IsPlan ? Loc.T($"Chat.List.Plan.{View.Subtype}") : Loc.T($"Chat.List.Tool.{View.Subtype}");

    public string Title => string.IsNullOrWhiteSpace(View.Summary) ? KindLabel : View.Summary!;

    public string? MetaText
    {
        get
        {
            var parts = new List<string>(3);
            if (IsPlan && View.StepsTotal is { } total && View.StepsCompleted is { } completed)
                parts.Add(Loc.F("Work.0159", completed, total));
            if (View.DurationMs is { } duration)
                parts.Add(duration < 1000 ? $"{duration}ms" : $"{duration / 1000.0:0.0}s");
            if (!string.Equals(View.TimeSource, "receiver_observed", StringComparison.OrdinalIgnoreCase))
                parts.Add(Loc.T("Chat.List.ObservedTime"));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }

    public string AccessibleText => $"{KindLabel}，{Title}，{TimeText}" + (MetaText is { } meta ? "，" + meta : string.Empty);
}
