using System.Text;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Mapping;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Desktop-only single-line summary of each branch's newest visible message or bounded timeline activity.
/// Never reads hidden thoughts or raw prompts; omitted on non-admin connector queries.
/// </summary>
internal static class BranchTraceSummaries
{
    private const int MaxSnippetLength = 72;

    public static IReadOnlyDictionary<Guid, string?> ForProject(
        IDataSession session,
        Project project,
        IReadOnlyList<ConversationBranch> branches)
    {
        var result = new Dictionary<Guid, string?>(branches.Count);
        if (branches.Count == 0) return result;

        var branchIds = branches.Select(branch => branch.BranchId).ToArray();

        var latestMessages = new Dictionary<Guid, MessageSummaryCandidate>();
        foreach (var branch in branches)
        {
            if (branch.MessageCount <= 0 && branch.LastMessageAt is null) continue;
            var latest = ConversationBranches.VisibleMessages(session)
                .Where(message => message.ProjectId == project.Id && message.BranchId == branch.BranchId)
                .OrderByDescending(message => message.CreatedAt)
                .ThenByDescending(message => message.Id)
                .Select(message => new MessageSummaryCandidate(
                    message.Id,
                    message.BranchId,
                    message.AuthorAgentId,
                    message.Kind,
                    message.Body,
                    message.CreatedAt))
                .FirstOrDefault();
            if (latest is not null) latestMessages[branch.BranchId] = latest;
        }

        // Latest visible timeline activity per branch in two narrow queries (no N+1).
        var maxActivityIds = (from row in session.QueryNoTracking<TimelineActivityRecord>()
                              join branch in session.QueryNoTracking<ConversationBranch>()
                                  on new { row.ProjectId, row.BranchId } equals new { branch.ProjectId, branch.BranchId }
                              where row.ProjectId == project.Id
                                    && branchIds.Contains(row.BranchId)
                                    && branch.DeletedAt == null
                                    && (branch.HistoryClearedAfterSeq == 0 || row.FirstObservedEventSeq > branch.HistoryClearedAfterSeq)
                              group row.Id by row.BranchId into grouped
                              select grouped.Max())
            .ToArray();

        var latestActivities = maxActivityIds.Length == 0
            ? new Dictionary<Guid, ActivitySummaryCandidate>()
            : session.QueryNoTracking<TimelineActivityRecord>()
                .Where(row => maxActivityIds.Contains(row.Id))
                .Select(row => new ActivitySummaryCandidate(
                    row.BranchId,
                    row.AgentId,
                    row.Kind,
                    row.Subtype,
                    row.Summary,
                    row.ObservedAt))
                .ToList()
                .ToDictionary(row => row.BranchId);

        var agentIds = latestMessages.Values
            .Where(item => item.AuthorAgentId is not null)
            .Select(item => item.AuthorAgentId!.Value)
            .Concat(latestActivities.Values.Select(item => item.AgentId))
            .Distinct()
            .ToArray();

        var agentNames = agentIds.Length == 0
            ? new Dictionary<Guid, string>()
            : session.QueryNoTracking<Agent>()
                .Where(agent => agentIds.Contains(agent.Id))
                .ToDictionary(agent => agent.Id, agent => agent.Name);

        var userCallName = latestMessages.Values.Any(item => item.AuthorAgentId is null)
            ? AuthorNames.UserCallName(session, project.TeamId)
            : null;

        var blankTextMessageIds = latestMessages.Values
            .Where(item => item.Kind == "text" && string.IsNullOrWhiteSpace(item.Body))
            .Select(item => item.Id)
            .ToArray();
        var attachmentMessages = blankTextMessageIds.Length == 0
            ? new HashSet<Guid>()
            : session.QueryNoTracking<MessageAttachment>()
                .Where(item => blankTextMessageIds.Contains(item.MessageId))
                .Select(item => item.MessageId)
                .Distinct()
                .ToHashSet();

        foreach (var branch in branches)
        {
            latestMessages.TryGetValue(branch.BranchId, out var message);
            latestActivities.TryGetValue(branch.BranchId, out var activity);

            var activityText = activity is not null ? FormatActivity(activity, agentNames) : null;
            var messageText = message is not null
                ? FormatMessage(message, agentNames, userCallName, attachmentMessages.Contains(message.Id))
                : null;

            if (activity is not null && activityText is not null
                && (message is null || messageText is null
                    || activity.ObservedAt > message.CreatedAt
                    || (activity.ObservedAt == message.CreatedAt && message.AuthorAgentId is null)))
            {
                result[branch.BranchId] = activityText;
            }
            else
            {
                result[branch.BranchId] = messageText ?? activityText;
            }
        }

        return result;
    }

    private static string? FormatMessage(
        MessageSummaryCandidate message,
        IReadOnlyDictionary<Guid, string> agentNames,
        string? userCallName,
        bool hasAttachments)
    {
        var snippet = CompactLine(message.Body);
        if (string.IsNullOrEmpty(snippet))
        {
            snippet = message.Kind != "text"
                ? "[卡片]"
                : hasAttachments ? "[附件]" : null;
        }
        if (string.IsNullOrEmpty(snippet)) return null;

        var author = message.AuthorAgentId is { } agentId
            ? agentNames.GetValueOrDefault(agentId)
            : string.IsNullOrWhiteSpace(userCallName) ? null : userCallName.Trim();

        return string.IsNullOrEmpty(author) ? snippet : $"{author}：{snippet}";
    }

    private static string? FormatActivity(ActivitySummaryCandidate activity, IReadOnlyDictionary<Guid, string> agentNames)
    {
        var snippet = CompactLine(activity.Summary);
        if (string.IsNullOrEmpty(snippet))
        {
            snippet = activity.Kind switch
            {
                "plan" => activity.Subtype switch
                {
                    "initial" => "计划开始",
                    "adjustment" => "计划调整",
                    "cleared" => "计划清空",
                    _ => "更新计划"
                },
                "tool" => activity.Subtype switch
                {
                    "command" => "执行命令",
                    "edit" => "编辑文件",
                    "read" => "读取文件",
                    "search" => "搜索",
                    "fetch" => "抓取网页",
                    "skill" => "加载 Skill",
                    _ => "工具调用"
                },
                "skill" => "加载 Skill",
                "subagent" => "子代理活动",
                _ => null
            };
        }
        if (string.IsNullOrEmpty(snippet)) return null;

        var author = agentNames.GetValueOrDefault(activity.AgentId);
        return string.IsNullOrEmpty(author) ? snippet : $"{author}：{snippet}";
    }

    internal static string? CompactLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var rawLine in text.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            // Strip common markdown heading/blockquote prefixes without altering content semantics.
            while (trimmed.Length > 0 && (trimmed[0] == '#' || trimmed[0] == '>'))
                trimmed = trimmed[1..].TrimStart();
            if (trimmed.Length == 0) continue;

            var builder = new StringBuilder(Math.Min(trimmed.Length, MaxSnippetLength + 1));
            var pendingSpace = false;
            foreach (var ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    pendingSpace = builder.Length > 0;
                    continue;
                }
                if (pendingSpace)
                {
                    builder.Append(' ');
                    pendingSpace = false;
                }
                builder.Append(ch);
                if (builder.Length > MaxSnippetLength) break;
            }
            if (builder.Length == 0) continue;
            var line = builder.ToString();
            if (line.Length <= MaxSnippetLength) return line;
            var end = MaxSnippetLength;
            if (char.IsHighSurrogate(line[end - 1])) end--;
            return line[..end] + "…";
        }
        return null;
    }

    private sealed record MessageSummaryCandidate(
        Guid Id,
        Guid BranchId,
        Guid? AuthorAgentId,
        string Kind,
        string Body,
        DateTimeOffset CreatedAt);

    private sealed record ActivitySummaryCandidate(
        Guid BranchId,
        Guid AgentId,
        string Kind,
        string Subtype,
        string? Summary,
        DateTimeOffset ObservedAt);
}
