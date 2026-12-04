using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<SharedSkillCatalogView> GetSharedSkillsAsync(Guid teamId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = session.QueryNoTracking<Team>().SingleOrDefault(team => team.Id == teamId) ?? throw Fail.NotFound("Team");
        return new SharedSkillCatalogView { TeamId = teamId, Entries = SharedSkillRules.Catalog(session, teamId) };
    }

    public async Task<SharedSkillDetailView> GetSharedSkillAsync(Guid skillId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        var row = session.QueryNoTracking<SharedSkill>().SingleOrDefault(item => item.Id == skillId && item.DeletedAt == null)
            ?? throw Fail.NotFound("Shared Skill");
        var files = session.QueryNoTracking<SharedSkillFile>().Where(item => item.SkillId == skillId).ToList();
        return SharedSkillRules.Detail(row, files);
    }

    public Task<CommandResult<SharedSkillView>> CreateSharedSkillAsync(Guid teamId, CreateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedSkillRetired();
    }

    public Task<CommandResult<SharedSkillView>> UpdateSharedSkillAsync(Guid skillId, UpdateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedSkillRetired();
    }

    public Task<CommandResult<SharedSkillView>> SetSharedSkillEnabledAsync(Guid skillId, SetSharedSkillEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedSkillRetired();
    }

    public Task<CommandResult<OkResult>> DeleteSharedSkillAsync(Guid skillId, DeleteSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        throw SharedSkillRetired();
    }

    private static BusinessException SharedSkillRetired() => new(
        BusinessErrorCodes.UnsupportedCapability,
        "Hub Skill management is read-only; install and manage Skills locally on each Receiver.");
}
