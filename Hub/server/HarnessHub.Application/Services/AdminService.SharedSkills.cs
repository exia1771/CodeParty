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

    public Task<CommandResult<SharedSkillView>> CreateSharedSkillAsync(Guid teamId, CreateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_skills.create", null, options, new { team_id = teamId, command }, context =>
        {
            context.RequireAdmin();
            _ = context.Session.Query<Team>().SingleOrDefault(team => team.Id == teamId) ?? throw Fail.NotFound("Team");
            if (context.Session.Query<SharedSkill>().Count(row => row.TeamId == teamId && row.DeletedAt == null) >= SharedSkillRules.MaxSkillsPerTeam)
                throw Fail.Validation($"A team may have at most {SharedSkillRules.MaxSkillsPerTeam} shared Skill definitions.", "team_id");
            SharedSkillRules.ValidateMetadata(command.DisplayName, command.Description);
            var bundle = SharedSkillRules.ValidateBundle(command.Files);
            var skillId = Guid.NewGuid();
            var row = SharedSkill.Create(skillId, teamId, command.DisplayName, command.Description,
                bundle.DefinitionVersion, bundle.Files.Count, bundle.TotalBytes, command.Enabled, context.Now);
            context.Session.Add(row);
            foreach (var file in bundle.Files)
                context.Session.Add(SharedSkillFile.Create(skillId, file.Path, file.ContentBase64, file.ByteSize, file.Sha256));
            return Task.FromResult(SharedSkillRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<SharedSkillView>> UpdateSharedSkillAsync(Guid skillId, UpdateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_skills.update", null, options, new { skill_id = skillId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedSkill>().SingleOrDefault(item => item.Id == skillId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Shared Skill");
            RequireSkillVersion(row, command.ExpectedVersion);
            SharedSkillRules.ValidateMetadata(command.DisplayName, command.Description);
            var bundle = SharedSkillRules.ValidateBundle(command.Files);
            var existingFiles = context.Session.Query<SharedSkillFile>().Where(item => item.SkillId == skillId).ToList();
            foreach (var old in existingFiles) context.Session.Remove(old);
            foreach (var file in bundle.Files)
                context.Session.Add(SharedSkillFile.Create(skillId, file.Path, file.ContentBase64, file.ByteSize, file.Sha256));
            row.Update(command.DisplayName, command.Description, bundle.DefinitionVersion, bundle.Files.Count, bundle.TotalBytes, context.Now);
            return Task.FromResult(SharedSkillRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<SharedSkillView>> SetSharedSkillEnabledAsync(Guid skillId, SetSharedSkillEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_skills.set_enabled", null, options, new { skill_id = skillId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedSkill>().SingleOrDefault(item => item.Id == skillId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Shared Skill");
            RequireSkillVersion(row, command.ExpectedVersion);
            row.SetEnabled(command.Enabled, context.Now);
            return Task.FromResult(SharedSkillRules.View(row));
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    public Task<CommandResult<OkResult>> DeleteSharedSkillAsync(Guid skillId, DeleteSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.shared_skills.delete", null, options, new { skill_id = skillId, command }, context =>
        {
            context.RequireAdmin();
            var row = context.Session.Query<SharedSkill>().SingleOrDefault(item => item.Id == skillId && item.DeletedAt == null)
                ?? throw Fail.NotFound("Shared Skill");
            RequireSkillVersion(row, command.ExpectedVersion);
            var existingFiles = context.Session.Query<SharedSkillFile>().Where(item => item.SkillId == skillId).ToList();
            foreach (var old in existingFiles) context.Session.Remove(old);
            row.Delete(context.Now);
            return Task.FromResult(new OkResult { Ok = true });
        }, cancellationToken: cancellationToken, authorize: context => { context.RequireAdmin(); return Task.CompletedTask; });

    private static void RequireSkillVersion(SharedSkill row, int expected)
    {
        if (expected < 1 || row.Version != expected)
            throw new BusinessException(BusinessErrorCodes.VersionConflict, "The shared Skill definition changed; refresh before saving.");
        if (row.Version == int.MaxValue)
            throw new BusinessException(BusinessErrorCodes.VersionConflict, "The shared Skill version cannot be advanced.");
    }
}
