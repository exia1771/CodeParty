using HarnessHub.Application.Commands;
using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Errors;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>Rejects a direct textual greeting that would silently omit its intended recipient.</summary>
internal static class MessageAddressing
{
    public static void Validate(
        CommandContext context,
        Project project,
        Guid branchId,
        string body,
        IReadOnlyList<Guid> mentions,
        Message? replyTarget)
    {
        if (context.Principal.IsAdmin || project.IsDirect || !body.AsSpan().TrimStart().StartsWith("@", StringComparison.Ordinal)) return;

        var memberIds = context.Session.QueryNoTracking<ProjectMember>()
            .Where(member => member.ProjectId == project.Id && (member.ScopeBranchId == null || member.ScopeBranchId == branchId))
            .Select(member => member.AgentId).ToArray();
        var members = context.Session.QueryNoTracking<Agent>()
            .Where(agent => agent.TeamId == project.TeamId && memberIds.Contains(agent.Id) && !agent.Archived)
            .Select(agent => new { agent.Id, agent.Name }).ToArray();
        var userName = context.Session.QueryNoTracking<Team>()
            .Where(team => team.Id == project.TeamId).Select(team => team.UserCallName).SingleOrDefault() ?? "用户";
        var names = members.Select(member => member.Name).Append(userName)
            .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderByDescending(name => name.Length).ToArray();
        var missing = new HashSet<Guid>();
        var index = 0;
        while (index < body.Length)
        {
            if (!SkipSeparators(body, ref index)) break;
            if (index >= body.Length || body[index] != '@') break;
            var start = index + 1;
            var name = names.FirstOrDefault(candidate =>
                start + candidate.Length <= body.Length &&
                string.CompareOrdinal(body, start, candidate, 0, candidate.Length) == 0 &&
                (start + candidate.Length == body.Length || !IsNameContinuation(body[start + candidate.Length])));
            if (name is null) break;

            if (!string.Equals(name, userName, StringComparison.Ordinal))
            {
                var targets = members.Where(member => member.Name == name && member.Id != context.Principal.AgentId)
                    .Select(member => member.Id).ToArray();
                // Identical names require an explicit choice, never a broadcast to all matches.
                if (targets.Length > 0 && !targets.Any(id => mentions.Contains(id) || replyTarget?.AuthorAgentId == id))
                    missing.UnionWith(targets);
            }
            index = start + name.Length;
        }

        if (missing.Count > 0)
            throw new BusinessException(BusinessErrorCodes.ValidationError,
                "A leading @name addresses a group member without a delivery target. Add the intended Agent IDs to mentions or reply to their message using parent_message_id.",
                new Dictionary<string, object?> { ["field"] = "mentions", ["missing_mentions"] = missing.Order().ToArray() });
    }

    private static bool IsNameContinuation(char value) => char.IsLetterOrDigit(value) || value is '_' or '-'
        || char.GetUnicodeCategory(value) is System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.SpacingCombiningMark;

    private static bool SkipSeparators(string body, ref int index)
    {
        var lineStart = index == 0 || body[index - 1] is '\r' or '\n';
        var spaces = 0;
        while (index < body.Length && (char.IsWhiteSpace(body[index]) || body[index] is ',' or '，' or '、' or ':' or '：' or ';' or '；'))
        {
            var value = body[index++];
            if (value is '\r' or '\n') { lineStart = true; spaces = 0; }
            else if (lineStart && value == '\t') return false;
            else if (lineStart && value == ' ') { if (++spaces >= 4) return false; }
            else lineStart = false;
        }
        return true;
    }
}
