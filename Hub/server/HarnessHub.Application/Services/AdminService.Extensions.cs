using HarnessHub.Application.Errors;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Errors;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Domain;

namespace HarnessHub.Application.Services;

public sealed partial class AdminService
{
    public async Task<ReceiverExtensionsView> GetReceiverExtensionsAsync(Guid connectorId, CancellationToken cancellationToken = default)
    {
        RequireDesktopAdmin();
        await using var session = await sessions.BeginReadAsync(cancellationToken);
        _ = ReceiverModelSettingsRules.RequireActiveConnector(session, connectorId);
        var row = session.QueryNoTracking<ReceiverExtensionCatalogState>().SingleOrDefault(item => item.ConnectorId == connectorId);
        return ReceiverExtensionsRules.View(session, connectorId, row, clock.UtcNow);
    }

    public Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverExtensionsAsync(Guid projectId,
        RequestReceiverExtensionsCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        executor.ExecuteAdminAsync("admin.receivers.request_extensions", projectId, options, command,
            context =>
            {
                var project = context.Session.Query<Project>().SingleOrDefault(item => item.Id == projectId && item.ArchivedAt == null)
                    ?? throw Fail.NotFound("Project");
                var member = context.Session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == command.MembershipId)
                    ?? throw Fail.NotFound("Membership");
                if (command.ExpectedGeneration < 0 || command.ExpectedGeneration != member.SessionGeneration ||
                    member.ParticipationConnectorId != command.ExpectedConnectorId)
                    throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The native conversation or selected receiver has changed.");
                var row = context.Session.Query<ReceiverExtensionCatalogState>().SingleOrDefault(item => item.ConnectorId == command.ExpectedConnectorId);
                if (row is null || row.ReceiverInstanceId != command.ExpectedReceiverInstanceId || !ReceiverExtensionsRules.IsOnline(context.Session, row, context.Now))
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "The receiver must provide a current catalog while connected.");
                if (row.CatalogVersion != command.ExpectedCatalogVersion)
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "The extension catalog changed; refresh before selecting.");
                var catalog = ReceiverModelSettingsRules.Read<ReceiverExtensionCatalog>(row.CatalogJson)!;
                if (!catalog.ExclusiveSelection)
                    throw new BusinessException(BusinessErrorCodes.UnsupportedCapability, "The receiver cannot confirm exclusive extension loading.");
                var ids = ReceiverExtensionsRules.ValidateIds(command.ExtensionIds);
                if (ids.Any(id => !catalog.Entries.Any(entry => entry.ExtensionId == id)))
                    throw Fail.Validation("The selection contains an unavailable extension.", "extension_ids");
                if (!SharedMcpRules.IsCurrentSelection(context.Session, command.ExpectedConnectorId, ids, catalog))
                    throw new BusinessException(BusinessErrorCodes.VersionConflict, "A shared MCP definition changed or was deleted; refresh before selecting.");
                if (project.IsTaskConversation && project.TaskDirectoryUnavailable)
                    throw Fail.InvalidTransition("Restore the delegation's original directory before changing its native context.");
                WorkspaceBindings.RequireCanRequest(context, member);
                var report = context.Session.Query<ReceiverReport>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == member.MembershipId);
                var state = ReceiverModelSettingsRules.Read<ReceiverReportCommand>(report?.StateJson);
                if (state?.Queue.Unknown > 0)
                    throw new BusinessException(BusinessErrorCodes.ResourceBusy, "Confirm the previous native execution has ended before changing extensions.");
                var desired = new ReceiverExtensionSelection { CatalogVersion = catalog.Version, ExtensionIds = ids,
                    DefinitionVersions = ids.ToDictionary(id => id, id => catalog.Entries.Single(entry => entry.ExtensionId == id).DefinitionVersion, StringComparer.Ordinal) };
                member.SelectExtensions(ReceiverModelSettingsRules.Json(desired));
                var baseBranchId = BranchSessions.BaseBranch(member, project);
                var basePath = WorkspaceBindings.DesiredPath(member, project);
                var branchOverride = WorkspaceBindings.BranchOverridePath(context.Session, member, project, baseBranchId);
                WorkspaceBindings.Request(context, member, basePath, branchWorkspace: branchOverride, explicitBranchWorkspace: true);
                return Task.FromResult(WorkspaceBindings.ToView(context.Session, member, member, project));
            }, cancellationToken: cancellationToken,
            authorize: context =>
            {
                context.RequireAdmin();
                if (command.ExpectedConnectorId == Guid.Empty || command.ExpectedReceiverInstanceId == Guid.Empty || command.MembershipId == Guid.Empty)
                    throw Fail.Validation("A current membership, connector and receiver instance are required.");
                var connector = ReceiverModelSettingsRules.RequireActiveConnector(context.Session, command.ExpectedConnectorId);
                var member = context.Session.Query<ProjectMember>().SingleOrDefault(item => item.ProjectId == projectId && item.MembershipId == command.MembershipId);
                if (member is null || member.AgentId != connector.AgentId || member.ParticipationConnectorId != connector.Id)
                    throw new BusinessException(BusinessErrorCodes.ParticipationStale, "The selected receiver membership has changed.");
                return Task.CompletedTask;
            });
}
