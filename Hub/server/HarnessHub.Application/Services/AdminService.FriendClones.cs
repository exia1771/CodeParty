using System.Globalization;
using System.Text;
using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Serialization;
using System.Text.Json;
using HarnessHub.Application.Roles;
using HarnessHub.Domain;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<FriendClonePreviewView> GetFriendClonePreviewAsync(
        Guid projectId,
        FriendClonePreviewQuery query,
        CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        return Preview(session, projectId, query, requireDesktop: true);
    }

    public Task<CommandResult<FriendCloneResult>> CreateFriendCloneAsync(
        Guid projectId,
        CreateFriendCloneCommand command,
        CommandOptions options,
        CancellationToken cancellationToken = default)
    {
        return executor.ExecuteAdminAsync(
            "admin.friend_clones.create",
            projectId,
            options,
            command,
            context =>
            {
                context.RequireAdmin();
                var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");
                if (project.BranchRevision != command.ExpectedBranchRevision)
                    throw ConversationBranches.Conflict(project, "The branch changed before the clone was created.");
                var branch = context.Session.Query<ConversationBranch>().SingleOrDefault(item =>
                    item.ProjectId == projectId && item.BranchId == command.BranchId && item.DeletedAt == null)
                    ?? throw Fail.NotFound("Conversation branch");
                var sourceMember = context.Session.Query<ProjectMember>().SingleOrDefault(item =>
                    item.ProjectId == projectId && item.MembershipId == command.SourceMembershipId)
                    ?? throw Fail.NotFound("Membership");
                var source = context.Session.Query<Agent>().SingleOrDefault(item => item.Id == sourceMember.AgentId && !item.Archived)
                    ?? throw Fail.NotFound("Member");
                if (sourceMember.ScopeBranchId is { } scoped && scoped != branch.BranchId)
                    throw Fail.NotFound("Member");

                var created = FriendCloneCreator.Create(context.Session, project, branch, sourceMember, source,
                    command, context.Principal.PrincipalId, context.Now);
                var agent = created.Agent;
                var member = created.Member;
                var connector = created.Connector;
                var startState = created.State.StartState;

                context.Emit("project.member_added", agent.Id, project.Version,
                    new { agent_id = agent.Id, membership_id = member.MembershipId, branch_id = branch.BranchId });
                context.Emit("receiver.clone_state_changed", agent.Id, 1,
                    new { project_id = projectId, agent_id = agent.Id, membership_id = member.MembershipId,
                        branch_id = branch.BranchId, start_state = startState, start_detail = (string?)null });

                return Task.FromResult(new FriendCloneResult
                {
                    AgentId = agent.Id,
                    MembershipId = member.MembershipId,
                    ConnectorId = connector.Id,
                    Name = agent.Name,
                    ScopeBranchId = branch.BranchId,
                    SourceAgentId = source.Id,
                    StartState = startState,
                    StartDetail = null
                });
            },
            cancellationToken: cancellationToken);
    }

    internal static FriendClonePreviewView Preview(IDataSession session, Guid projectId, FriendClonePreviewQuery query, bool requireDesktop)
    {
        var project = session.QueryNoTracking<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
            ?? throw Fail.NotFound("Project");
        if (project.BranchRevision != query.ExpectedBranchRevision)
            throw ConversationBranches.Conflict(project, "The branch changed before the preview.");
        var branch = session.QueryNoTracking<ConversationBranch>().SingleOrDefault(item =>
            item.ProjectId == projectId && item.BranchId == query.BranchId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Conversation branch");
        var member = session.QueryNoTracking<ProjectMember>().SingleOrDefault(item =>
            item.ProjectId == projectId && item.MembershipId == query.SourceMembershipId)
            ?? throw Fail.NotFound("Membership");
        if (member.ScopeBranchId is { } scoped && scoped != branch.BranchId)
            throw Fail.NotFound("Member");
        var source = session.QueryNoTracking<Agent>().SingleOrDefault(item => item.Id == member.AgentId && !item.Archived)
            ?? throw Fail.NotFound("Member");
        var role = string.IsNullOrWhiteSpace(source.Role) ? null
            : session.QueryNoTracking<TeamRole>().SingleOrDefault(item => item.TeamId == project.TeamId && item.RoleKey == source.Role);
        var model = RouteModelSettingsRules.View(session, member, branch.BranchId, DateTimeOffset.UtcNow).Effective;
        var defaultName = NextName(session, projectId, branch.BranchId, source.Name);
        var rolePrompt = role?.Prompt;
        var effective = string.IsNullOrWhiteSpace(rolePrompt) ? source.Responsibilities
            : string.IsNullOrWhiteSpace(source.Responsibilities) ? rolePrompt
            : rolePrompt + "\n\n" + source.Responsibilities;
        return new()
        {
            SourceAgentId = source.Id,
            SourceName = source.Name,
            DefaultName = defaultName,
            Role = source.Role,
            RoleDisplayName = role?.DisplayName,
            RolePrompt = rolePrompt,
            AgentPreferences = source.Responsibilities,
            EffectivePrompt = effective,
            PromptOverrideAllowed = true,
            Permissions = source.Permissions.ToArray(),
            ShowThoughts = source.ShowThoughts,
            AvatarRef = source.AvatarRef,
            Model = model,
            NameAvailable = !VisibleNames(session, projectId, branch.BranchId).Contains(NameKey(defaultName)),
            Warnings = []
        };
    }

    internal static string NextName(IDataSession session, Guid projectId, Guid branchId, string baseName)
    {
        var used = VisibleNames(session, projectId, branchId);
        var trimmed = baseName.Trim();
        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var candidate = FitName(trimmed, $" - {suffix}");
            if (!used.Contains(NameKey(candidate))) return candidate;
        }

        throw Fail.Validation("No available default name remains in this branch.", "name");
    }

    /// <summary>Keeps the suffix and never splits a Unicode text element (CJK surrogate pair / emoji).</summary>
    private static string FitName(string baseName, string suffix)
    {
        var room = BusinessLimits.MaxNameLength - suffix.Length;
        if (room <= 0) return suffix.Trim();
        var builder = new StringBuilder();
        var used = 0;
        var elements = StringInfo.GetTextElementEnumerator(baseName);
        while (elements.MoveNext())
        {
            var element = elements.GetTextElement();
            if (used + element.Length > room) break;
            builder.Append(element);
            used += element.Length;
        }
        var trimmed = builder.ToString().TrimEnd();
        return (trimmed.Length == 0 ? string.Empty : trimmed) + suffix;
    }

    internal static HashSet<string> VisibleNames(IDataSession session, Guid projectId, Guid branchId)
    {
        var visible = from member in session.QueryNoTracking<ProjectMember>()
                      join agent in session.QueryNoTracking<Agent>() on member.AgentId equals agent.Id
                      where member.ProjectId == projectId && (member.ScopeBranchId == null || member.ScopeBranchId == branchId)
                          && !agent.Archived
                      select agent;
        var names = visible.Select(agent => agent.Name).ToList();
        names.AddRange(session.QueryNoTracking<FriendCloneName>()
            .Where(item => item.ProjectId == projectId && item.BranchId == branchId &&
                visible.Any(agent => agent.Id == item.AgentId))
            .Select(item => item.NameKey));
        return names.Select(NameKey).ToHashSet(StringComparer.Ordinal);
    }

    internal static string NameKey(string name) =>
        name.Trim().Normalize(NormalizationForm.FormC).ToUpper(CultureInfo.InvariantCulture);
}
