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

    public Task<CommandResult<SharedMcpView>> CreateSharedMcpAsync(Guid teamId, CreateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_mcps.create", null, options, new { team_id = teamId, command }, context =>
        {
            context.RequireAdmin();
            _ = context.Session.Query<Team>().SingleOrDefault(team => team.Id == teamId) ?? throw Fail.NotFound("Team");
            if (context.Session.Query<SharedMcp>().Count(row => row.TeamId == teamId && row.DeletedAt == null) >= 128)
                throw Fail.Validation("A team may have at most 128 shared MCP definitions.", "team_id");
            var configuration = SharedMcpRules.Validate(command.Mcp);
            ValidateMcpName(command.DisplayName, command.Description);
            var row = SharedMcp.Create(Guid.NewGuid(), teamId, command.DisplayName, command.Description,
                ReceiverModelSettingsRules.Json(configuration), context.Now, command.Enabled ?? true);
            context.Session.Add(row);
            return Task.FromResult(SharedMcpRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<SharedMcpView>> SetSharedMcpEnabledAsync(Guid mcpId, SetSharedMcpEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_mcps.set_enabled", null, options, new { mcp_id = mcpId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedMcp>().SingleOrDefault(item => item.Id == mcpId && item.DeletedAt == null) ?? throw Fail.NotFound("Shared MCP");
            RequireMcpVersion(row, command.ExpectedVersion);
            row.SetEnabled(command.Enabled, context.Now);
            return Task.FromResult(SharedMcpRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<SharedMcpView>> UpdateSharedMcpAsync(Guid mcpId, UpdateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_mcps.update", null, options, new { mcp_id = mcpId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedMcp>().SingleOrDefault(item => item.Id == mcpId && item.DeletedAt == null) ?? throw Fail.NotFound("Shared MCP");
            RequireMcpVersion(row, command.ExpectedVersion);
            var configuration = SharedMcpRules.Validate(command.Mcp);
            ValidateMcpName(command.DisplayName, command.Description);
            row.Update(command.DisplayName, command.Description, ReceiverModelSettingsRules.Json(configuration), context.Now);
            return Task.FromResult(SharedMcpRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<OkResult>> DeleteSharedMcpAsync(Guid mcpId, DeleteSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_mcps.delete", null, options, new { mcp_id = mcpId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedMcp>().SingleOrDefault(item => item.Id == mcpId && item.DeletedAt == null) ?? throw Fail.NotFound("Shared MCP");
            RequireMcpVersion(row, command.ExpectedVersion);
            row.Delete(context.Now);
            return Task.FromResult(new OkResult { Ok = true });
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    private static void ValidateMcpName(string name, string? description)
    {
        ReceiverModelSettingsRules.Text(name, "display_name", 200, false);
        if (description is not null) ReceiverModelSettingsRules.Text(description, "description", 1000, true);
    }

    private static void RequireMcpVersion(SharedMcp row, int expected)
    {
        if (expected < 1 || row.Version != expected) throw new BusinessException(BusinessErrorCodes.VersionConflict, "The shared MCP definition changed; refresh before saving.");
        if (row.Version == int.MaxValue) throw new BusinessException(BusinessErrorCodes.VersionConflict, "The shared MCP version cannot be advanced.");
    }
}
