using System.Text;
using System.Text.Json;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Contracts.Sessions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Session tasks (docs/contracts/session-tasks.md): harness declarations (§3), plan-based inference on accepted
/// work snapshots (§4) and retention (§5). Errors name the failed rule and field only, never the text.
/// </summary>
internal static class SessionTasks
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };

    private static readonly HashSet<string> SettableStatuses = new(StringComparer.Ordinal)
    { SessionTaskStatuses.Active, SessionTaskStatuses.Completed, SessionTaskStatuses.Abandoned };

    /// <summary>Validated, normalized session_tasks.set payload.</summary>
    public sealed record Declaration(string Status, string? Title, string? Summary, IReadOnlyList<string>? Scope);

    public static Declaration Validate(SetSessionTaskCommand? command)
    {
        if (command is null) throw Fail.Validation("A session task body is required.");
        var status = command.Status ?? SessionTaskStatuses.Active;
        if (!SettableStatuses.Contains(status))
            throw Fail.Validation("status must be active, completed or abandoned.", "status");

        string? title = null;
        if (command.Title is not null)
        {
            title = command.Title.Trim();
            ReceiverWorkRules.Single(title, "title", 1, SessionTaskLimits.MaxTitleLength);
        }
        else if (status == SessionTaskStatuses.Active)
            throw Fail.Validation("title is required to start or keep a task.", "title");

        if (command.Summary is not null)
            ReceiverWorkRules.Text(command.Summary, "summary", 0, SessionTaskLimits.MaxSummaryLength);

        if (command.Scope is { } scope)
        {
            if (scope.Count > SessionTaskLimits.MaxScopeEntries)
                throw Fail.Validation($"At most {SessionTaskLimits.MaxScopeEntries} scope entries.", "scope");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < scope.Count; index++)
            {
                ReceiverWorkRules.Single(scope[index], $"scope[{index}]", 1, SessionTaskLimits.MaxScopeEntryLength);
                if (!seen.Add(scope[index])) throw Fail.Validation("scope entries must be unique.", $"scope[{index}]");
            }
        }
        return new Declaration(status, title, command.Summary, command.Scope);
    }

    public static SessionTaskRecord? Current(IDataSession session, Guid projectId, Guid membershipId, Guid branchId) =>
        session.Query<SessionTaskRecord>().SingleOrDefault(item => item.ProjectId == projectId &&
            item.MembershipId == membershipId && item.BranchId == branchId && item.Status == SessionTaskRecord.ActiveStatus);

    /// <summary>§3 inside the command transaction.</summary>
    public static async Task<SessionTaskSetResult> DeclareAsync(IDataSession session, ProjectMember member, Guid branchId,
        Declaration declaration, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = Current(session, member.ProjectId, member.MembershipId, branchId);
        var scopeJson = declaration.Scope is null ? null : JsonSerializer.Serialize(declaration.Scope, HarnessJson.Options);
        var sessionKey = CurrentSessionKey(session, member.ProjectId, member.MembershipId, branchId);

        if (declaration.Status == SessionTaskStatuses.Active)
        {
            if (current is not null && string.Equals(current.Title, declaration.Title, StringComparison.Ordinal))
            {
                if (current.Origin != SessionTaskOrigins.Declared) current.MarkDeclared(SessionTaskOrigins.Declared, now);
                current.Describe(declaration.Summary, scopeJson, now);
                return Result(current, null);
            }

            Guid? replaced = null;
            if (current is not null)
            {
                current.End(SessionTaskStatuses.Replaced, now);
                replaced = current.TaskId;
                // The filtered unique index allows one active row; end the old one before inserting the new one.
                await session.SaveChangesAsync(cancellationToken);
            }
            var started = SessionTaskRecord.Start(member.ProjectId, member.AgentId, member.MembershipId, branchId, sessionKey,
                SessionTaskOrigins.Declared, declaration.Title!, now);
            started.Describe(declaration.Summary, scopeJson, now);
            session.Add(started);
            Trim(session, member.ProjectId, member.MembershipId, branchId, started);
            return Result(started, replaced);
        }

        if (current is null)
        {
            if (declaration.Title is null)
                throw Fail.InvalidTransition("There is no current task to end; give a title to record a finished task.");
            var finished = SessionTaskRecord.Start(member.ProjectId, member.AgentId, member.MembershipId, branchId, sessionKey,
                SessionTaskOrigins.Declared, declaration.Title, now);
            finished.Describe(declaration.Summary, scopeJson, now);
            finished.End(declaration.Status, now);
            session.Add(finished);
            Trim(session, member.ProjectId, member.MembershipId, branchId, finished);
            return Result(finished, null);
        }

        if (declaration.Title is not null && !string.Equals(current.Title, declaration.Title, StringComparison.Ordinal))
            current.Rename(declaration.Title, now);
        current.Describe(declaration.Summary, scopeJson, now);
        current.End(declaration.Status, now);
        return Result(current, null);
    }

    /// <summary>§4 inside an accepted receiver-work sync, after the identity and revision fences.</summary>
    public static async Task<SessionTaskRecord?> ObserveAsync(IDataSession session, ProjectMember member, Guid branchId, string sessionKey,
        ReceiverWorkSnapshot snapshot, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var current = Current(session, member.ProjectId, member.MembershipId, branchId);
        if (current is not null && current.SessionKey.Length > 0 &&
            !string.Equals(current.SessionKey, sessionKey, StringComparison.Ordinal))
        {
            current.End(SessionTaskStatuses.Interrupted, now);
            await session.SaveChangesAsync(cancellationToken);
            current = null;
        }

        var plan = snapshot.Plan;
        if (current is not null && current.Origin == SessionTaskOrigins.Declared)
        {
            if (plan.Count > 0) current.AttachPlan(SerializePlan(snapshot), sessionKey, now);
            else current.AdoptSession(sessionKey);
            return current;
        }
        if (plan.Count == 0)
        {
            current?.AdoptSession(sessionKey);
            return current;
        }

        if (current is not null)
        {
            var previous = ReadPlan(current.PlanJson)?.Plan ?? Array.Empty<ReceiverWorkPlanEntry>();
            if (!Replaces(previous, plan))
            {
                current.AttachPlan(SerializePlan(snapshot), sessionKey, now);
                return current;
            }
            var allDone = previous.Count > 0 && previous.All(entry => entry.Status == ReceiverWorkPlanStatuses.Completed);
            current.End(allDone ? SessionTaskStatuses.Completed : SessionTaskStatuses.Replaced, now);
            await session.SaveChangesAsync(cancellationToken);
        }

        var started = SessionTaskRecord.Start(member.ProjectId, member.AgentId, member.MembershipId, branchId, sessionKey,
            SessionTaskOrigins.Inferred, InferredTitle(plan), now);
        started.AttachPlan(SerializePlan(snapshot), sessionKey, now);
        session.Add(started);
        Trim(session, member.ProjectId, member.MembershipId, branchId, started);
        return started;
    }

    /// <summary>A Hub-side fresh session replaces the native session; its current task ends, history stays.</summary>
    public static void Interrupt(IDataSession session, Guid projectId, Guid membershipId, Guid branchId, DateTimeOffset now) =>
        Current(session, projectId, membershipId, branchId)?.End(SessionTaskStatuses.Interrupted, now);

    /// <summary>A replacement shares no entry text with the previous plan (and the previous plan existed).</summary>
    private static bool Replaces(IReadOnlyList<ReceiverWorkPlanEntry> previous, IReadOnlyList<ReceiverWorkPlanEntry> next)
    {
        if (previous.Count == 0) return false;
        var texts = previous.Select(entry => entry.Text.Trim()).ToHashSet(StringComparer.Ordinal);
        return !next.Any(entry => texts.Contains(entry.Text.Trim()));
    }

    private static string InferredTitle(IReadOnlyList<ReceiverWorkPlanEntry> plan)
    {
        var entry = plan.FirstOrDefault(item => item.Status == ReceiverWorkPlanStatuses.InProgress) ?? plan[0];
        var builder = new StringBuilder(entry.Text.Length);
        var space = false;
        foreach (var c in entry.Text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = builder.Length > 0; continue; }
            if (space) { builder.Append(' '); space = false; }
            builder.Append(c);
        }
        var title = builder.ToString();
        if (title.Length == 0) return "（未命名任务）";
        if (title.Length <= SessionTaskLimits.MaxTitleLength) return title;
        var cut = SessionTaskLimits.MaxTitleLength;
        if (char.IsHighSurrogate(title[cut - 1])) cut--;
        return title[..cut];
    }

    /// <summary>The plan plus each step's newest items, without thinking text.</summary>
    public static string SerializePlan(ReceiverWorkSnapshot snapshot)
    {
        var steps = snapshot.Steps.Select(step =>
        {
            var items = step.Items.Count > SessionTaskLimits.MaxItemsPerStep
                ? step.Items.Skip(step.Items.Count - SessionTaskLimits.MaxItemsPerStep).ToArray()
                : step.Items.ToArray();
            for (var index = 0; index < items.Length; index++)
                if (items[index].Text is not null) items[index] = items[index] with { Text = null };
            return step with { Items = items, ItemsTruncated = step.ItemsTruncated || step.Items.Count > items.Length };
        }).ToArray();
        return JsonSerializer.Serialize(new SessionTaskPlanSnapshot
        {
            Plan = snapshot.Plan, Steps = steps, PlanUpdatedAt = snapshot.PlanUpdatedAt
        }, HarnessJson.Options);
    }

    public static SessionTaskPlanSnapshot? ReadPlan(string? json)
    {
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<SessionTaskPlanSnapshot>(json, StoredOptions); }
        catch (JsonException) { return null; }
    }

    public static IReadOnlyList<string> ReadScope(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json, StoredOptions) ?? Array.Empty<string>(); }
        catch (JsonException) { return Array.Empty<string>(); }
    }

    private static string CurrentSessionKey(IDataSession session, Guid projectId, Guid membershipId, Guid branchId) =>
        session.Query<ReceiverWorkState>().Where(item => item.ProjectId == projectId && item.MembershipId == membershipId &&
            item.BranchId == branchId).Select(item => item.SessionKey).SingleOrDefault() ?? string.Empty;

    /// <summary>§5: keep the newest RetainedPerRoute tasks; the earliest-ended finished tasks go first, the current one never.</summary>
    private static void Trim(IDataSession session, Guid projectId, Guid membershipId, Guid branchId, SessionTaskRecord added)
    {
        var rows = session.Query<SessionTaskRecord>().Where(item => item.ProjectId == projectId &&
            item.MembershipId == membershipId && item.BranchId == branchId).ToList();
        if (!rows.Contains(added)) rows.Add(added);
        var excess = rows.Count - SessionTaskLimits.RetainedPerRoute;
        if (excess <= 0) return;
        foreach (var stale in rows.Where(item => !item.IsActive && !ReferenceEquals(item, added))
                     .OrderBy(item => item.EndedAt).ThenBy(item => item.Id).Take(excess).ToList())
            session.Remove(stale);
    }

    private static SessionTaskSetResult Result(SessionTaskRecord row, Guid? replaced) => new()
    {
        TaskId = row.TaskId, Title = row.Title, Status = row.Status, Origin = row.Origin, ReplacedTaskId = replaced
    };
}
