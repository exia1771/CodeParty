using System.Globalization;
using HarnessHub.Client.ViewModels.Members;

namespace HarnessHub.Client.ViewModels.Chat;

/// <summary>
/// One attempt at a legacy task, ended or not: who ran it, through which harness, how it ended, and what the
/// last report said (model, effort, whole-tree totals). Numbers come from the service as reported;
/// a run that never reported shows unknowns, not zeros.
/// </summary>
public sealed class RunRecordViewModel(
    int attemptNumber,
    string runnerName,
    string executionState,
    DateTimeOffset? startedAt,
    DateTimeOffset? endedAt,
    string? harnessText,
    bool isFinal,
    RunViewModel? run)
{
    public int AttemptNumber { get; } = attemptNumber;

    public string Title => $"第 {AttemptNumber} 次 · {RunnerName}";

    public string RunnerName { get; } = runnerName;

    public string StateText { get; } = StateLabel(executionState);

    /// <summary>True when the attempt is over (succeeded, failed, canceled, interrupted).</summary>
    public bool IsEnded => endedAt is not null;

    public string TimeText
    {
        get
        {
            if (startedAt is not { } start)
            {
                return "还没开始";
            }

            var from = Format(start);
            return endedAt is { } end
                ? $"{from} – {Format(end)}（{Duration(end - start)}）"
                : $"{from} 开始，进行中";
        }
    }

    /// <summary>"Codex CLI 0.9" / "接入方未声明"; the harness is whatever the reporting connector declared.</summary>
    public string HarnessText { get; } = harnessText ?? "接入方未声明";

    /// <summary>The service marked the last report as final (the run has ended).</summary>
    public bool IsFinal { get; } = isFinal;

    public string ReportText => run is null
        ? "运行报告读取失败"
        : run.Snapshot.ObservedAt is null
            ? "没有收到运行报告"
            : IsFinal ? $"最终报告 · {run.UpdatedText}" : run.UpdatedText;

    public string? ModelSummary => run?.Snapshot.ObservedAt is null ? null : run.ModelSummary;

    /// <summary>Whole-tree totals from the service; falls back to the run's own reported usage.</summary>
    public string? UsageText => run switch
    {
        null => null,
        { TotalLine: { } total } => total,
        _ => $"{run.UsageLine} · {run.CostText}"
    };

    public string? UsageNote => run?.TotalNote;

    public override string ToString() => $"{Title}，{StateText}，{TimeText}，{HarnessText}";

    private static string Format(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
    }

    private static string Duration(TimeSpan span) => span.TotalMinutes switch
    {
        < 1 => "不到 1 分钟",
        < 60 => $"{(int)span.TotalMinutes} 分钟",
        _ => $"{(int)span.TotalHours} 小时 {span.Minutes} 分钟"
    };

    private static string StateLabel(string state) => state switch
    {
        "accepted" => "已领取，还没开始",
        "running" => "进行中",
        "cancel_requested" => "已请求取消，等确认停止",
        "succeeded" => "已完成",
        "failed" => "失败",
        "canceled" => "已取消",
        "interrupted" => "中断",
        "unknown" => "状态未知",
        _ => state
    };
}
