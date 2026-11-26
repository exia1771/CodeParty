using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Mapping;
using HarnessHub.Application.Telemetry;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Telemetry;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class QueryService
{
    public async Task<ProjectSnapshotView> GetSnapshotAsync(
        Guid projectId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        var now = clock.UtcNow;

        var members = BuildMembers(session, project, projectId).Members;
        var tasks = BuildTaskSummaries(session, projectId);
        var messages = BuildRecentMessages(session, projectId, project.ActiveBranchId);
        var activeRuns = BuildActiveRuns(session, projectId, now);
        var usage = BuildUsage(session, projectId, UsageScopes.Project, projectId, activeOnly: false, now);
        var cursor = session.QueryNoTracking<EventRecord>()
            .Where(record => record.ProjectId == projectId)
            .Select(record => (long?)record.Seq)
            .Max() ?? 0;

        return new ProjectSnapshotView
        {
            Project = ConnectorProjectView(session, project) with { ActiveTaskConversationCount = CountActiveTaskConversations(session, project.Id) },
            Members = members,
            RecentMessages = messages,
            Tasks = tasks,
            ActiveRuns = activeRuns,
            Usage = usage,
            ActiveReceiverTurns = BuildActiveReceiverTurns(session, project),
            EventCursor = cursor,
            GeneratedAt = now
        };
    }

    public async Task<RunTreeView> GetRunTreeAsync(
        Guid projectId,
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = LoadProject(session, projectId);
        var run = session.QueryNoTracking<Run>().SingleOrDefault(item => item.Id == runId)
            ?? throw Fail.NotFound("Run");
        _ = session.QueryNoTracking<TaskItem>()
            .SingleOrDefault(task => task.Id == run.TaskId && task.ProjectId == projectId)
            ?? throw Fail.NotFound("Task");

        return BuildRunTree(session, run, clock.UtcNow);
    }

    public async Task<MemberStatusView> GetMemberStatusAsync(
        Guid projectId,
        Guid agentId,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        _ = session.QueryNoTracking<Agent>()
            .SingleOrDefault(agent => agent.Id == agentId && agent.TeamId == project.TeamId)
            ?? throw Fail.NotFound("Member");

        var runs = (
            from run in session.QueryNoTracking<Run>()
            join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
            where task.ProjectId == projectId &&
                  run.AgentId == agentId &&
                  (run.ExecutionState == RunState.Accepted ||
                   run.ExecutionState == RunState.Running ||
                   run.ExecutionState == RunState.CancelRequested ||
                   run.ExecutionState == RunState.Unknown)
            orderby run.StartedAt
            select run).ToList();

        var now = clock.UtcNow;
        var statuses = new List<MemberRunStatusView>(runs.Count);
        foreach (var run in runs)
        {
            var title = session.QueryNoTracking<TaskItem>()
                .Where(task => task.Id == run.TaskId)
                .Select(task => task.Title)
                .SingleOrDefault() ?? string.Empty;
            var tree = BuildRunTree(session, run, now);
            var root = tree.Root;
            statuses.Add(new MemberRunStatusView
            {
                RunId = run.Id,
                TaskId = run.TaskId,
                TaskTitle = title,
                ExecutionState = DomainEnumText.ToWire(run.ExecutionState),
                Freshness = root?.Freshness ?? TelemetryFreshness.Unknown,
                ReceivedAt = root?.ReceivedAt,
                Quality = root?.Quality ?? "unknown",
                ChildrenVisibility = root?.ChildrenVisibility ?? "unknown",
                OverLimit = root?.OverLimit ?? false,
                Latest = root?.Latest
            });
        }

        return new MemberStatusView
        {
            AgentId = agentId,
            ActiveRunCount = statuses.Count,
            Runs = statuses
        };
    }

    public async Task<UsageSummaryView> GetUsageAsync(
        Guid projectId,
        string scope,
        Guid? scopeId,
        bool activeOnly,
        CancellationToken cancellationToken = default)
    {
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var project = LoadProject(session, projectId);
        var now = clock.UtcNow;
        var normalized = (scope ?? string.Empty).Trim().ToLowerInvariant();

        switch (normalized)
        {
            case UsageScopes.Project:
                return BuildUsage(session, projectId, UsageScopes.Project, null, activeOnly, now);

            case UsageScopes.Task:
            {
                if (scopeId is null)
                {
                    throw Fail.Validation("scope_id is required for task usage.", "scope_id");
                }

                var task = session.QueryNoTracking<TaskItem>()
                    .SingleOrDefault(item => item.Id == scopeId.Value && item.ProjectId == projectId)
                    ?? throw Fail.NotFound("Task");
                return BuildUsage(session, projectId, UsageScopes.Task, task.Id, activeOnly, now);
            }

            case UsageScopes.Run:
            {
                if (scopeId is null)
                {
                    throw Fail.Validation("scope_id is required for run usage.", "scope_id");
                }

                var run = session.QueryNoTracking<Run>().SingleOrDefault(item => item.Id == scopeId.Value)
                    ?? throw Fail.NotFound("Run");
                _ = session.QueryNoTracking<TaskItem>()
                    .SingleOrDefault(task => task.Id == run.TaskId && task.ProjectId == projectId)
                    ?? throw Fail.NotFound("Task");
                return BuildUsage(session, projectId, UsageScopes.Run, run.Id, activeOnly, now);
            }

            case UsageScopes.Agent:
            {
                if (scopeId is null)
                {
                    throw Fail.Validation("scope_id is required for agent usage.", "scope_id");
                }

                _ = session.QueryNoTracking<Agent>()
                    .SingleOrDefault(agent => agent.Id == scopeId.Value && agent.TeamId == project.TeamId)
                    ?? throw Fail.NotFound("Member");
                return BuildUsage(session, projectId, UsageScopes.Agent, scopeId.Value, activeOnly, now);
            }

            default:
                throw Fail.Validation("scope must be project, task, run or agent.", "scope");
        }
    }

    private IReadOnlyList<TaskSummaryView> BuildTaskSummaries(IDataSession session, Guid projectId)
    {
        var projects = VisibleTaskProjects(session, projectId);
        var projectIds = projects.Keys.ToArray();
        var tasks = session.QueryNoTracking<TaskItem>()
            .Where(task => task.ProjectId == projectId || (projectIds.Contains(task.ProjectId) && task.ParentTaskId == null))
            .OrderBy(task => task.CreatedAt)
            .ThenBy(task => task.Id)
            .ToList();

        var ownerIds = tasks.Where(task => task.OwnerAgentId is not null)
            .Select(task => task.OwnerAgentId!.Value)
            .Distinct()
            .ToArray();
        var owners = session.QueryNoTracking<Agent>()
            .Where(agent => ownerIds.Contains(agent.Id))
            .ToDictionary(agent => agent.Id, agent => agent.Name);

        return tasks
            .Select(task => ToTaskSummary(
                task,
                task.OwnerAgentId is null ? null : owners.GetValueOrDefault(task.OwnerAgentId.Value), projects))
            .ToArray();
    }

    private static IReadOnlyList<MessageView> BuildRecentMessages(IDataSession session, Guid projectId, Guid activeBranchId)
    {
        // conversation-branches.md §4: the snapshot shows the active branch only.
        var messages = ConversationBranches.VisibleMessages(session)
            .Where(message => message.ProjectId == projectId && message.BranchId == activeBranchId && message.ParentMessageId == null)
            .OrderByDescending(message => message.CreatedAt)
            .ThenByDescending(message => message.Id)
            .Take(50)
            .ToList();
        messages.Reverse();

        var names = AuthorNames.Load(session, messages);
        var replyStats = LoadReplyStats(session, messages);
        var attachments = LoadAttachments(session, messages);

        return messages
            .Select(message =>
            {
                var (replyCount, lastReplyAt) = ReplyStatsOf(replyStats, message);
                return Projections.ToView(
                    message,
                    names.Of(message),
                    replyCount,
                    lastReplyAt,
                    AttachmentsOf(attachments, message));
            })
            .ToArray();
    }

    private IReadOnlyList<RunTreeView> BuildActiveRuns(IDataSession session, Guid projectId, DateTimeOffset now)
    {
        var runs = (
            from run in session.QueryNoTracking<Run>()
            join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
            where task.ProjectId == projectId &&
                  (run.ExecutionState == RunState.Accepted ||
                   run.ExecutionState == RunState.Running ||
                   run.ExecutionState == RunState.CancelRequested ||
                   run.ExecutionState == RunState.Unknown)
            orderby run.StartedAt
            select run)
            .Take(BusinessLimits.ActiveRunsPerProject)
            .ToList();

        return runs.Select(run => BuildRunTree(session, run, now)).ToArray();
    }

    private RunTreeView BuildRunTree(IDataSession session, Run run, DateTimeOffset now)
    {
        var spans = session.QueryNoTracking<ExecutionSpan>()
            .Where(span => span.RunId == run.Id)
            .ToList();
        var latest = LoadLatestReports(session, run.Id);

        TelemetryNodeView? BuildNode(ExecutionSpan span)
        {
            var row = latest.GetValueOrDefault(span.Id);
            var report = ParseReport(row?.ReportJson) ?? ParseReport(span.LatestReportJson);
            var children = spans
                .Where(child => child.ParentSpanId == span.Id)
                .OrderBy(child => child.CreatedAt)
                .Select(BuildNode)
                .Where(node => node is not null)
                .Select(node => node!)
                .ToArray();

            return new TelemetryNodeView
            {
                SpanId = span.Id,
                ParentSpanId = span.ParentSpanId,
                Kind = DomainEnumText.ToWire(span.Kind),
                Label = span.Label,
                ExternalReference = span.ExternalReference,
                LatestSeq = span.LatestSeq,
                ReceivedAt = row?.ReceivedAt,
                Freshness = TelemetryFreshness.Compute(run.ExecutionState, row?.ReceivedAt, now, options),
                Quality = report is null ? "unknown" : UsageAggregation.Wire(report.Usage.InputTokens.Quality),
                ChildrenVisibility = report is null ? "unknown" : Wire(report.ChildrenVisibility),
                OverLimit = IsOverLimit(report),
                Latest = report,
                Children = children
            };
        }

        var root = spans
            .Where(span => span.Kind == SpanKind.Root)
            .Select(BuildNode)
            .FirstOrDefault();

        return new RunTreeView
        {
            RunId = run.Id,
            TaskId = run.TaskId,
            AgentId = run.AgentId,
            AttemptNumber = run.AttemptNumber,
            ExecutionState = DomainEnumText.ToWire(run.ExecutionState),
            StartedAt = run.StartedAt,
            EndedAt = run.EndedAt,
            Root = root
        };
    }

    private UsageSummaryView BuildUsage(
        IDataSession session,
        Guid projectId,
        string scope,
        Guid? scopeId,
        bool activeOnly,
        DateTimeOffset now)
    {
        IQueryable<Run> query;

        switch (scope)
        {
            case UsageScopes.Task when scopeId is not null:
            {
                var descendants = CollectTaskTree(session, projectId, scopeId.Value);
                query = from run in session.QueryNoTracking<Run>()
                        join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
                        where task.ProjectId == projectId && descendants.Contains(task.Id)
                        select run;
                break;
            }

            case UsageScopes.Run when scopeId is not null:
                query = session.QueryNoTracking<Run>().Where(run => run.Id == scopeId.Value);
                break;

            case UsageScopes.Agent when scopeId is not null:
                query = from run in session.QueryNoTracking<Run>()
                        join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
                        where task.ProjectId == projectId && run.AgentId == scopeId.Value
                        select run;
                break;

            default:
                query = from run in session.QueryNoTracking<Run>()
                        join task in session.QueryNoTracking<TaskItem>() on run.TaskId equals task.Id
                        where task.ProjectId == projectId
                        select run;
                break;
        }

        if (activeOnly)
        {
            query = query.Where(run =>
                run.ExecutionState == RunState.Accepted ||
                run.ExecutionState == RunState.Running ||
                run.ExecutionState == RunState.CancelRequested ||
                run.ExecutionState == RunState.Unknown);
        }

        var runs = query.ToList();
        var roots = new List<UsageNode>();
        DateTimeOffset? asOf = null;

        foreach (var run in runs)
        {
            var (node, receivedAt) = BuildUsageNode(session, run);

            // A run without spans contributes nothing known. Keep it in the aggregate as unknown
            // instead of dropping it, so totals are partial rather than silently complete.
            roots.Add(node ?? UsageAggregation.FromReport(null, Array.Empty<UsageNode>()));

            if (receivedAt is not null && (asOf is null || receivedAt > asOf))
            {
                asOf = receivedAt;
            }
        }

        var aggregate = UsageAggregation.AggregateUsage(roots);
        return UsageAggregation.ToSummary(aggregate, scope, scopeId, asOf);
    }

    private (UsageNode? Node, DateTimeOffset? AsOf) BuildUsageNode(IDataSession session, Run run)
    {
        var spans = session.QueryNoTracking<ExecutionSpan>()
            .Where(span => span.RunId == run.Id)
            .ToList();
        if (spans.Count == 0)
        {
            return (null, null);
        }

        var latest = LoadLatestReports(session, run.Id);
        DateTimeOffset? asOf = null;

        UsageNode Build(ExecutionSpan span)
        {
            var row = latest.GetValueOrDefault(span.Id);
            if (row is not null && (asOf is null || row.ReceivedAt > asOf))
            {
                asOf = row.ReceivedAt;
            }

            var report = ParseReport(row?.ReportJson) ?? ParseReport(span.LatestReportJson);
            var children = spans
                .Where(child => child.ParentSpanId == span.Id)
                .OrderBy(child => child.CreatedAt)
                .Select(Build)
                .ToArray();
            return UsageAggregation.FromReport(report, children);
        }

        var root = spans
            .Where(span => span.Kind == SpanKind.Root)
            .Select(Build)
            .FirstOrDefault();

        return (root, asOf);
    }

    private static Dictionary<Guid, LatestReportRow> LoadLatestReports(IDataSession session, Guid runId)
    {
        var rows = (
            from report in session.QueryNoTracking<TelemetryReport>()
            join span in session.QueryNoTracking<ExecutionSpan>() on report.SpanId equals span.Id
            where span.RunId == runId && report.Seq == span.LatestSeq
            select new { report.SpanId, report.ReportJson, report.ReceivedAt })
            .ToList();

        return rows
            .GroupBy(row => row.SpanId)
            .ToDictionary(
                group => group.Key,
                group => new LatestReportRow(
                    group.Key,
                    group.OrderByDescending(row => row.ReceivedAt).First().ReportJson,
                    group.OrderByDescending(row => row.ReceivedAt).First().ReceivedAt));
    }

    private static IReadOnlyList<Guid> CollectTaskTree(IDataSession session, Guid projectId, Guid rootTaskId)
    {
        var tasks = session.QueryNoTracking<TaskItem>()
            .Where(task => task.ProjectId == projectId)
            .Select(task => new { task.Id, task.ParentTaskId })
            .ToList();

        var result = new List<Guid> { rootTaskId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootTaskId);
        var seen = new HashSet<Guid> { rootTaskId };

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in tasks.Where(task => task.ParentTaskId == current))
            {
                if (seen.Add(child.Id))
                {
                    result.Add(child.Id);
                    queue.Enqueue(child.Id);
                }
            }
        }

        return result;
    }

    private static RuntimeReport? ParseReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RuntimeReport>(json, HarnessJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsOverLimit(RuntimeReport? report)
    {
        if (report is null ||
            report.Context.UsedTokens.Value is not long used ||
            report.Context.WindowTokens.Value is not long window ||
            window <= 0)
        {
            return false;
        }

        return used > window;
    }

    private static string Wire(ChildrenVisibility visibility) => visibility switch
    {
        ChildrenVisibility.Complete => "complete",
        ChildrenVisibility.Partial => "partial",
        _ => "unknown"
    };

    private sealed record LatestReportRow(Guid SpanId, string ReportJson, DateTimeOffset ReceivedAt);
}
