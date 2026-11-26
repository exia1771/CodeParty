using HarnessHub.Application.Abstractions;
using HarnessHub.Application.Errors;
using HarnessHub.Application.Validation;
using HarnessHub.Contracts.Collaboration;
using HarnessHub.Domain;

namespace HarnessHub.Application.FreeCollaboration;

/// <summary>Limits and projections for proposals and execution approvals (docs/contracts/free-collaboration.md).</summary>
public static class FreeCollaborationRules
{
    public const int MaxTitle = BusinessLimits.MaxTitleLength;
    public const int MaxDescription = 8000;
    public const int MaxAcceptanceItems = 20;
    public const int MaxAcceptanceText = 500;
    public const int MaxNote = 2000;
    public const int MaxSummary = 4000;
    public const int MaxOpenItems = 20;
    public const int MaxOpenItemText = 500;

    public static IReadOnlySet<string> ProposalStateValues { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ProposalStates.Pending,
        ProposalStates.Confirmed,
        ProposalStates.Declined,
        ProposalStates.Withdrawn
    };

    public static IReadOnlySet<string> ExecutionApprovalStateValues { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        ExecutionApprovalStates.Pending,
        ExecutionApprovalStates.Approved,
        ExecutionApprovalStates.Rejected,
        ExecutionApprovalStates.Withdrawn,
        ExecutionApprovalStates.Closed
    };

    /// <summary>
    /// Proposal content: title 1-200, description 0-8000, 1-20 acceptance items of 1-500. At least one
    /// item, like tasks.create, so the task a confirmation creates has something to accept against.
    /// </summary>
    public static (string Title, string Description, IReadOnlyList<string> Acceptance) ValidateProposalContent(
        string? title,
        string? description,
        IReadOnlyList<string>? acceptance)
    {
        var validTitle = CommandValidation.Text(title, "title", 1, MaxTitle);
        var validDescription = CommandValidation.Text(description ?? string.Empty, "description", 0, MaxDescription);
        var items = acceptance ?? Array.Empty<string>();
        if (items.Count is 0 or > MaxAcceptanceItems)
        {
            throw Fail.Validation($"acceptance must contain 1-{MaxAcceptanceItems} items.", "acceptance");
        }

        return (
            validTitle,
            validDescription,
            items.Select(item => CommandValidation.Text(item, "acceptance", 1, MaxAcceptanceText)).ToArray());
    }

    /// <summary>The optional artifact report: summary up to 4000, 0-20 open items of 1-500.</summary>
    public static (string? Summary, IReadOnlyList<string> OpenItems) ValidateReport(
        string? summary,
        IReadOnlyList<string>? openItems)
    {
        var validSummary = CommandValidation.OptionalText(summary, "summary", MaxSummary);
        if (string.IsNullOrWhiteSpace(validSummary))
        {
            validSummary = null;
        }

        var items = openItems ?? Array.Empty<string>();
        if (items.Count > MaxOpenItems)
        {
            throw Fail.Validation($"open_items must contain at most {MaxOpenItems} items.", "open_items");
        }

        return (
            validSummary,
            items.Select(item => CommandValidation.Text(item, "open_items", 1, MaxOpenItemText)).ToArray());
    }

    public static ProposalView ToView(IDataSession session, TaskProposal proposal)
    {
        var names = AgentNames(session, proposal.ProposerAgentId, proposal.SuggestedExecutorAgentId);
        var scopeId = proposal.TaskId is { } taskId ? session.QueryNoTracking<Project>()
            .Where(project => project.RootTaskId == taskId).Select(project => (Guid?)project.Id).SingleOrDefault() : null;
        return ToView(proposal, names) with { ConversationProjectId = scopeId };
    }

    public static ProposalView ToView(TaskProposal proposal, IReadOnlyDictionary<Guid, string> names) => new()
    {
        ProposalId = proposal.Id,
        ProjectId = proposal.ProjectId,
        MessageId = proposal.MessageId,
        ProposerAgentId = proposal.ProposerAgentId,
        ProposerName = names.GetValueOrDefault(proposal.ProposerAgentId),
        Title = proposal.Title,
        Description = proposal.Description,
        Acceptance = proposal.Acceptance.ToArray(),
        SuggestedExecutorAgentId = proposal.SuggestedExecutorAgentId,
        SuggestedExecutorName = proposal.SuggestedExecutorAgentId is { } executor ? names.GetValueOrDefault(executor) : null,
        State = proposal.State,
        Revision = proposal.Revision,
        Version = proposal.Version,
        TaskId = proposal.TaskId,
        ExecutionApprovalId = proposal.ExecutionApprovalId,
        DecisionNote = proposal.DecisionNote,
        DecidedAt = proposal.DecidedAt,
        CreatedAt = proposal.CreatedAt,
        UpdatedAt = proposal.UpdatedAt
    };

    public static ExecutionApprovalView ToView(IDataSession session, ExecutionApproval approval)
    {
        var names = AgentNames(session, approval.ExecutorAgentId);
        var titles = TaskTitles(session, approval.TaskId);
        return ToView(approval, names, titles);
    }

    public static ExecutionApprovalView ToView(
        ExecutionApproval approval,
        IReadOnlyDictionary<Guid, string> names,
        IReadOnlyDictionary<Guid, string> taskTitles) => new()
    {
        ApprovalId = approval.Id,
        ProjectId = approval.ProjectId,
        TaskId = approval.TaskId,
        TaskTitle = taskTitles.GetValueOrDefault(approval.TaskId),
        ExecutorAgentId = approval.ExecutorAgentId,
        ExecutorName = names.GetValueOrDefault(approval.ExecutorAgentId),
        RequestedByAgentId = approval.RequestedByAgentId,
        MessageId = approval.MessageId,
        Source = approval.Source,
        State = approval.State,
        Note = approval.Note,
        DecisionNote = approval.DecisionNote,
        Version = approval.Version,
        CreatedAt = approval.CreatedAt,
        DecidedAt = approval.DecidedAt
    };

    public static IReadOnlyDictionary<Guid, string> AgentNames(IDataSession session, params Guid?[] agentIds)
    {
        var ids = agentIds.Where(id => id is not null).Select(id => id!.Value).Distinct().ToArray();
        return ids.Length == 0
            ? new Dictionary<Guid, string>()
            : session.QueryNoTracking<Agent>()
                .Where(agent => ids.Contains(agent.Id))
                .ToDictionary(agent => agent.Id, agent => agent.Name);
    }

    public static IReadOnlyDictionary<Guid, string> TaskTitles(IDataSession session, params Guid[] taskIds)
    {
        var ids = taskIds.Distinct().ToArray();
        return ids.Length == 0
            ? new Dictionary<Guid, string>()
            : session.QueryNoTracking<TaskItem>()
                .Where(task => ids.Contains(task.Id))
                .ToDictionary(task => task.Id, task => task.Title);
    }
}
