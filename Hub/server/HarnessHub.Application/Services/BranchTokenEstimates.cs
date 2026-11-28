using System.Text.Json;
using System.Text.Json.Serialization;
using HarnessHub.Application.Abstractions;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

/// <summary>
/// Display-only estimate from each member's native session total in this branch. A missing member,
/// session, or counter makes the whole branch unknown; partial totals would be misleading.
/// </summary>
internal static class BranchTokenEstimates
{
    private static readonly JsonSerializerOptions StoredOptions = new(HarnessJson.Options)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };

    public static IReadOnlyDictionary<Guid, long?> ForProject(IDataSession session, Project project,
        IReadOnlyList<ConversationBranch> branches)
    {
        var members = session.QueryNoTracking<ProjectMember>().Where(item => item.ProjectId == project.Id).ToList();
        var rows = session.QueryNoTracking<BranchSession>().Where(item => item.ProjectId == project.Id).ToList()
            .ToDictionary(item => (item.MembershipId, item.BranchId));
        var reports = session.QueryNoTracking<ReceiverReport>().Where(item => item.ProjectId == project.Id).ToList()
            .ToDictionary(item => item.MembershipId);
        var result = new Dictionary<Guid, long?>(branches.Count);

        foreach (var branch in branches)
        {
            var branchMembers = members
                .Where(member => member.ScopeBranchId is null || member.ScopeBranchId == branch.BranchId)
                .ToList();
            long sum = 0;
            var complete = branchMembers.Count > 0;
            foreach (var member in branchMembers)
            {
                if (member.ParticipationConnectorId is not { } connectorId)
                {
                    complete = false;
                    break;
                }

                string? runtimeJson;
                if (BranchSessions.BaseBranch(member, project) == branch.BranchId)
                {
                    var receipt = WorkspaceBindings.Receipt(member);
                    var currentGeneration = member.SessionGeneration == 0 ||
                        receipt is { State: "ready" } && receipt.Generation == member.SessionGeneration &&
                        receipt.RequestId == member.SessionRequestId;
                    runtimeJson = currentGeneration &&
                        reports.GetValueOrDefault(member.MembershipId) is { } report && report.ConnectorId == connectorId
                        ? report.RuntimeJson : null;
                }
                else
                {
                    runtimeJson = rows.GetValueOrDefault((member.MembershipId, branch.BranchId)) is { } row &&
                        row.ConnectorId == connectorId ? row.RuntimeJson : null;
                }

                var tokens = SessionTokens(runtimeJson);
                if (tokens is not { } known || known > long.MaxValue - sum)
                {
                    complete = false;
                    break;
                }
                sum += known;
            }
            result[branch.BranchId] = complete ? sum : null;
        }
        return result;
    }

    private static long? SessionTokens(string? runtimeJson)
    {
        if (string.IsNullOrEmpty(runtimeJson)) return null;
        ReceiverRuntime? runtime;
        try { runtime = JsonSerializer.Deserialize<ReceiverRuntime>(runtimeJson, StoredOptions); }
        catch (JsonException) { return null; }
        var usage = runtime?.SessionUsage;
        if (usage?.Coverage != "self" || usage.InputTokens?.Value is not { } input ||
            usage.OutputTokens?.Value is not { } output || input < 0 || output < 0 || output > long.MaxValue - input)
            return null;
        // Cached input is already included in input. Latest-turn usage must not be added either.
        return input + output;
    }
}
