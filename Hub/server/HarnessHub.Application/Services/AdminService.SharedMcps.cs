using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<SharedMcpCatalogView> GetSharedMcpsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId) ?? throw Fail.NotFound("Team");
        return new SharedMcpCatalogView { TeamId = teamId, Entries = SharedMcpRules.Catalog(session, teamId) };
    }

    public Task<CommandResult<SharedMcpView>> CreateSharedMcpAsync(Guid teamId, CreateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedMcpRetired();
    }

    public Task<CommandResult<SharedMcpView>> SetSharedMcpEnabledAsync(Guid mcpId, SetSharedMcpEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedMcpRetired();
    }

    public Task<CommandResult<SharedMcpView>> UpdateSharedMcpAsync(Guid mcpId, UpdateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedMcpRetired();
    }

    public Task<CommandResult<OkResult>> DeleteSharedMcpAsync(Guid mcpId, DeleteSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedMcpRetired();
    }

    private static BusinessException SharedMcpRetired() => new(
        BusinessErrorCodes.UnsupportedCapability,
        "Hub MCP management is read-only; install and configure MCP servers locally on each Receiver.");
}
