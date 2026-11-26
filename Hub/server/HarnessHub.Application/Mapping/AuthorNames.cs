using HarnessHub.Application.Abstractions;
using HarnessHub.Domain;

namespace HarnessHub.Application.Mapping;

/// <summary>
/// author_name of message views: a friend-authored message carries the friend's name; a user-authored message
/// (no author agent) carries the team's user call name, null when unset.
/// </summary>
public sealed class AuthorNames
{
    private readonly IReadOnlyDictionary<Guid, string> agentNames;
    private readonly IReadOnlyDictionary<Guid, string?> userCallNames;

    private AuthorNames(IReadOnlyDictionary<Guid, string> agentNames, IReadOnlyDictionary<Guid, string?> userCallNames)
    {
        this.agentNames = agentNames;
        this.userCallNames = userCallNames;
    }

    /// <summary>Loads the friend names and per-project user call names needed for these messages (two narrow queries).</summary>
    public static AuthorNames Load(IDataSession session, IReadOnlyCollection<Message> messages)
    {
        var agentIds = messages.Where(message => message.AuthorAgentId is not null)
            .Select(message => message.AuthorAgentId!.Value)
            .Distinct()
            .ToArray();
        var agents = agentIds.Length == 0
            ? new Dictionary<Guid, string>()
            : session.QueryNoTracking<Agent>()
                .Where(agent => agentIds.Contains(agent.Id))
                .ToDictionary(agent => agent.Id, agent => agent.Name);

        var projectIds = messages.Where(message => message.AuthorAgentId is null)
            .Select(message => message.ProjectId)
            .Distinct()
            .ToArray();
        Dictionary<Guid, string?> callNames = projectIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : (from project in session.QueryNoTracking<Project>()
               join team in session.QueryNoTracking<Team>() on project.TeamId equals team.Id
               where projectIds.Contains(project.Id)
               select new { project.Id, team.UserCallName })
                .ToDictionary(row => row.Id, row => (string?)row.UserCallName);

        return new AuthorNames(agents, callNames);
    }

    public string? Of(Message message) => message.AuthorAgentId is { } agentId
        ? agentNames.GetValueOrDefault(agentId)
        : userCallNames.GetValueOrDefault(message.ProjectId);

    /// <summary>The team's user call name; null when unset or the team is unknown.</summary>
    public static string? UserCallName(IDataSession session, Guid teamId) =>
        session.QueryNoTracking<Team>()
            .Where(team => team.Id == teamId)
            .Select(team => team.UserCallName)
            .SingleOrDefault();

    /// <summary>User call names of every team, for list projections.</summary>
    public static Dictionary<Guid, string?> UserCallNames(IDataSession session) =>
        session.QueryNoTracking<Team>().ToDictionary(team => team.Id, team => team.UserCallName);
}
