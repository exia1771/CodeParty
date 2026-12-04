using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    /// <summary>
    /// Remote Skill add requests from Hub are retired; Skills are installed locally on each Receiver.
    /// </summary>
    public Task<CommandResult<ReceiverSkillRequestView>> AddReceiverSkillAsync(Guid connectorId,
        AddReceiverSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw new BusinessException(
            BusinessErrorCodes.UnsupportedCapability,
            "Remote Skill installation from Hub is retired; install Skills locally on each Receiver.");
    }

    public async Task<ReceiverSkillRequestsView> GetReceiverSkillRequestsAsync(Guid connectorId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var rows = session.QueryNoTracking<ReceiverSkillRequest>()
            .Where(row => row.ConnectorId == connectorId)
            .OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id)
            .ToList();
        return new ReceiverSkillRequestsView { ConnectorId = connectorId, Requests = rows.Select(View).ToArray() };
    }

    private static ReceiverSkillRequestView View(ReceiverSkillRequest row) => new()
    {
        RequestId = row.Id,
        ConnectorId = row.ConnectorId,
        Path = row.Path,
        DisplayName = row.DisplayName,
        Description = row.Description,
        Status = row.Status,
        Error = row.Error,
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt
    };
}
