/**
 * Frozen desktop RPC service and method allowlist reflected from the real C# implementation at
 * commit 99b367e. Method keys are CLR MethodKey strings; parameters retain
 * CLR types, optional/default/nullability metadata. Do not hand-edit entries.
 */
import { deepFreeze } from './freeze.mjs';

export const DESKTOP_SERVICES = deepFreeze([
  {
    "key": "admin",
    "contract": "HarnessHub.Contracts.IAdminService",
    "methods": [
      {
        "name": "AcceptDiscoveredReceiverAsync",
        "methodKey": "AcceptDiscoveredReceiverAsync(System.Guid,HarnessHub.Contracts.Receivers.AcceptDiscoveredReceiverCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.AcceptDiscoveredReceiverResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.AcceptDiscoveredReceiverResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "discoveryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.AcceptDiscoveredReceiverCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "AddProjectMembersAsync",
        "methodKey": "AddProjectMembersAsync(System.Guid,HarnessHub.Contracts.Admin.AddProjectMembersCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ProjectMembersResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ProjectMembersResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.AddProjectMembersCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "AddReceiverSkillAsync",
        "methodKey": "AddReceiverSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.AddReceiverSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverSkillRequestView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverSkillRequestView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.AddReceiverSkillCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ApproveKeyVaultEntryAsync",
        "methodKey": "ApproveKeyVaultEntryAsync(System.Guid,HarnessHub.Contracts.KeyVault.ApproveKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.ApproveKeyVaultEntryCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ArchiveProjectAsync",
        "methodKey": "ArchiveProjectAsync(System.Guid,HarnessHub.Contracts.Admin.ArchiveProjectCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.ArchiveProjectCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "BrowseReceiverDirectoriesAsync",
        "methodKey": "BrowseReceiverDirectoriesAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverDirectoryQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverDirectoryView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverDirectoryView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Receivers.ReceiverDirectoryQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ClearAgentThoughtsAsync",
        "methodKey": "ClearAgentThoughtsAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ClearConversationBranchHistoryAsync",
        "methodKey": "ClearConversationBranchHistoryAsync(System.Guid,System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateAgentAsync",
        "methodKey": "CreateAgentAsync(System.Guid,HarnessHub.Contracts.Admin.CreateAgentCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.AgentAdminView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.AgentAdminView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateAgentCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateConnectorAsync",
        "methodKey": "CreateConnectorAsync(System.Guid,HarnessHub.Contracts.Admin.CreateConnectorCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ConnectorView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ConnectorView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateConnectorCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateConversationBranchAsync",
        "methodKey": "CreateConversationBranchAsync(System.Guid,HarnessHub.Contracts.Branches.CreateConversationBranchCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.CreateConversationBranchCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateFriendCloneAsync",
        "methodKey": "CreateFriendCloneAsync(System.Guid,HarnessHub.Contracts.Branches.CreateFriendCloneCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.FriendCloneResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.FriendCloneResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.CreateFriendCloneCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateKeyVaultEntryAsync",
        "methodKey": "CreateKeyVaultEntryAsync(HarnessHub.Contracts.KeyVault.CreateKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.CreateKeyVaultEntryCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateProjectAsync",
        "methodKey": "CreateProjectAsync(System.Guid,HarnessHub.Contracts.Admin.CreateProjectCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateProjectCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateProjectWithInvitesAsync",
        "methodKey": "CreateProjectWithInvitesAsync(System.Guid,HarnessHub.Contracts.Admin.CreateProjectWithInvitesCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateProjectWithInvitesCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateSharedMcpAsync",
        "methodKey": "CreateSharedMcpAsync(System.Guid,HarnessHub.Contracts.Receivers.CreateSharedMcpCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.CreateSharedMcpCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateSharedSkillAsync",
        "methodKey": "CreateSharedSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.CreateSharedSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.CreateSharedSkillCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateTeamAsync",
        "methodKey": "CreateTeamAsync(HarnessHub.Contracts.Admin.CreateTeamCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateTeamCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "CreateTeamRoleAsync",
        "methodKey": "CreateTeamRoleAsync(System.Guid,HarnessHub.Contracts.Admin.CreateTeamRoleCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamRoleView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamRoleView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.CreateTeamRoleCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteConversationBranchAsync",
        "methodKey": "DeleteConversationBranchAsync(System.Guid,System.Guid,HarnessHub.Contracts.Branches.DeleteConversationBranchCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.DeleteConversationBranchCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteDecisionPresetAsync",
        "methodKey": "DeleteDecisionPresetAsync(System.Guid,System.Guid,HarnessHub.Contracts.Decisions.DeleteDecisionPresetCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetCatalogView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetCatalogView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "presetId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.DeleteDecisionPresetCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteDecisionProviderAsync",
        "methodKey": "DeleteDecisionProviderAsync(HarnessHub.Contracts.Decisions.DeleteDecisionProviderCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.DeleteDecisionProviderCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteKeyVaultEntryAsync",
        "methodKey": "DeleteKeyVaultEntryAsync(System.Guid,HarnessHub.Contracts.KeyVault.DeleteKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.DeleteKeyVaultEntryCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteSharedMcpAsync",
        "methodKey": "DeleteSharedMcpAsync(System.Guid,HarnessHub.Contracts.Receivers.DeleteSharedMcpCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "mcpId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.DeleteSharedMcpCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteSharedSkillAsync",
        "methodKey": "DeleteSharedSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.DeleteSharedSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "skillId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.DeleteSharedSkillCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DeleteTeamRoleAsync",
        "methodKey": "DeleteTeamRoleAsync(System.Guid,System.String,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "roleKey",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "DismissDiscoveredReceiverAsync",
        "methodKey": "DismissDiscoveredReceiverAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "discoveryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetArchivedProjectsAsync",
        "methodKey": "GetArchivedProjectsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.ProjectsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.ProjectsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBackgroundTaskHistoryAsync",
        "methodKey": "GetBackgroundTaskHistoryAsync(System.Guid,System.Guid,System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BackgroundTaskHistoryView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BackgroundTaskHistoryView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "sessionKey",
            "clrType": "System.String",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "taskId",
            "clrType": "System.String",
            "position": 4,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 5,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBackgroundTasksAsync",
        "methodKey": "GetBackgroundTasksAsync(System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BackgroundTaskListView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BackgroundTaskListView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBranchPermissionSettingsAsync",
        "methodKey": "GetBranchPermissionSettingsAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BranchPermissionSettingsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BranchPermissionSettingsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBranchReceiverWorkAsync",
        "methodKey": "GetBranchReceiverWorkAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverWorkListView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverWorkListView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBranchSessionsAsync",
        "methodKey": "GetBranchSessionsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Branches.BranchSessionListView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Branches.BranchSessionListView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetConversationReceiverAsync",
        "methodKey": "GetConversationReceiverAsync(System.Guid,System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ConversationReceiverView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ConversationReceiverView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDecisionPresetAsync",
        "methodKey": "GetDecisionPresetAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionPresetView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionPresetView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "presetId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDecisionPresetsAsync",
        "methodKey": "GetDecisionPresetsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionPresetCatalogView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionPresetCatalogView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDecisionProjectRulesAsync",
        "methodKey": "GetDecisionProjectRulesAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionProjectRulesView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionProjectRulesView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDecisionProviderCatalogAsync",
        "methodKey": "GetDecisionProviderCatalogAsync()",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionProviderCatalogView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 0,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDecisionServerProxyAsync",
        "methodKey": "GetDecisionServerProxyAsync()",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionServerProxyView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionServerProxyView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 0,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetDiscoveredReceiversAsync",
        "methodKey": "GetDiscoveredReceiversAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.DiscoveredReceiversResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.DiscoveredReceiversResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetFriendClonePreviewAsync",
        "methodKey": "GetFriendClonePreviewAsync(System.Guid,HarnessHub.Contracts.Branches.FriendClonePreviewQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Branches.FriendClonePreviewView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Branches.FriendClonePreviewView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Branches.FriendClonePreviewQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetKeyVaultAuditLogsAsync",
        "methodKey": "GetKeyVaultAuditLogsAsync(HarnessHub.Contracts.KeyVault.KeyVaultAuditQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.KeyVault.KeyVaultAccessLogView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.KeyVault.KeyVaultAccessLogView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.KeyVault.KeyVaultAuditQuery",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetKeyVaultCatalogAsync",
        "methodKey": "GetKeyVaultCatalogAsync()",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.KeyVault.KeyVaultCatalogView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.KeyVault.KeyVaultCatalogView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 0,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetKeyVaultEntryAsync",
        "methodKey": "GetKeyVaultEntryAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.KeyVault.KeyVaultEntryView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetKeyVaultUsageHistoryAsync",
        "methodKey": "GetKeyVaultUsageHistoryAsync(HarnessHub.Contracts.KeyVault.KeyVaultAuditQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.KeyVault.KeyVaultUsageRecordView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.KeyVault.KeyVaultUsageRecordView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.KeyVault.KeyVaultAuditQuery",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageThoughtAsync",
        "methodKey": "GetMessageThoughtAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.MessageThoughtView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.MessageThoughtView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "messageId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageThoughtSummariesAsync",
        "methodKey": "GetMessageThoughtSummariesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.MessageThoughtSummariesResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.MessageThoughtSummariesResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "messageIds",
            "clrType": "System.Collections.Generic.IReadOnlyList`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverCredentialsAsync",
        "methodKey": "GetReceiverCredentialsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverCredentialsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverCredentialsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverEventFailuresAsync",
        "methodKey": "GetReceiverEventFailuresAsync(System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[System.Collections.Generic.IReadOnlyList`1[HarnessHub.Contracts.Receivers.ReceiverEventFailureView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "System.Collections.Generic.IReadOnlyList`1[HarnessHub.Contracts.Receivers.ReceiverEventFailureView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverExtensionsAsync",
        "methodKey": "GetReceiverExtensionsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverExtensionsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverExtensionsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverModelSettingsAsync",
        "methodKey": "GetReceiverModelSettingsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverModelSettingsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverModelSettingsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverSkillRequestsAsync",
        "methodKey": "GetReceiverSkillRequestsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverSkillRequestsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverSkillRequestsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetReceiverWorkAsync",
        "methodKey": "GetReceiverWorkAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverWorkListView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverWorkListView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetRouteModelSettingsAsync",
        "methodKey": "GetRouteModelSettingsAsync(System.Guid,System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.RouteModelSettingsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.RouteModelSettingsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetSessionTasksAsync",
        "methodKey": "GetSessionTasksAsync(System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Sessions.SessionTaskListView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Sessions.SessionTaskListView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetSharedMcpsAsync",
        "methodKey": "GetSharedMcpsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.SharedMcpCatalogView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.SharedMcpCatalogView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetSharedSkillAsync",
        "methodKey": "GetSharedSkillAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.SharedSkillDetailView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.SharedSkillDetailView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "skillId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetSharedSkillsAsync",
        "methodKey": "GetSharedSkillsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.SharedSkillCatalogView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.SharedSkillCatalogView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTeamAgentsAsync",
        "methodKey": "GetTeamAgentsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Admin.AgentsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Admin.AgentsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTeamConnectorsAsync",
        "methodKey": "GetTeamConnectorsAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Admin.ConnectorsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Admin.ConnectorsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTeamRolesAsync",
        "methodKey": "GetTeamRolesAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Admin.TeamRolesResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Admin.TeamRolesResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTeamsAsync",
        "methodKey": "GetTeamsAsync()",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Admin.TeamsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Admin.TeamsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 0,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetUsageDashboardAsync",
        "methodKey": "GetUsageDashboardAsync(System.Guid,HarnessHub.Contracts.Admin.UsageDashboardQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Admin.UsageDashboardView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Admin.UsageDashboardView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Admin.UsageDashboardQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ImportDecisionPresetAsync",
        "methodKey": "ImportDecisionPresetAsync(System.Guid,HarnessHub.Contracts.Decisions.ImportDecisionPresetCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetImportResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetImportResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.ImportDecisionPresetCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "InviteProjectMembersAsync",
        "methodKey": "InviteProjectMembersAsync(System.Guid,HarnessHub.Contracts.Admin.InviteProjectMembersCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ProjectMembersResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.ProjectMembersResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.InviteProjectMembersCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "IssueAccessTokenAsync",
        "methodKey": "IssueAccessTokenAsync(System.Guid,HarnessHub.Contracts.Admin.IssueAccessTokenCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.IssueAccessTokenResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.IssueAccessTokenResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.IssueAccessTokenCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "IssueReceiverCredentialAsync",
        "methodKey": "IssueReceiverCredentialAsync(System.Guid,HarnessHub.Contracts.Receivers.IssueReceiverCredentialCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.IssueReceiverCredentialResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.IssueReceiverCredentialResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.IssueReceiverCredentialCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "IssueReceiverPairingAsync",
        "methodKey": "IssueReceiverPairingAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.IssueAccessTokenResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.IssueAccessTokenResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ListBrowserPreviewsAsync",
        "methodKey": "ListBrowserPreviewsAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[System.Collections.Generic.IReadOnlyList`1[HarnessHub.Contracts.Receivers.BrowserPreviewView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "System.Collections.Generic.IReadOnlyList`1[HarnessHub.Contracts.Receivers.BrowserPreviewView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "OpenDirectConversationAsync",
        "methodKey": "OpenDirectConversationAsync(System.Guid,HarnessHub.Contracts.Admin.OpenDirectConversationCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.OpenDirectConversationCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ReadBrowserPreviewAsync",
        "methodKey": "ReadBrowserPreviewAsync(System.Guid,System.Guid,System.Guid,System.Int64)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BrowserPreviewFrameView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BrowserPreviewFrameView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "previewId",
            "clrType": "System.Guid",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "afterSequence",
            "clrType": "System.Int64",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RefreshRouteModelCatalogAsync",
        "methodKey": "RefreshRouteModelCatalogAsync(System.Guid,System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.RouteModelSettingsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.RouteModelSettingsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RemoveProjectMemberAsync",
        "methodKey": "RemoveProjectMemberAsync(System.Guid,System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RenameConversationBranchAsync",
        "methodKey": "RenameConversationBranchAsync(System.Guid,System.Guid,HarnessHub.Contracts.Branches.RenameConversationBranchCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.RenameConversationBranchCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ReopenConversationBranchSessionsAsync",
        "methodKey": "ReopenConversationBranchSessionsAsync(System.Guid,System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestReceiverExtensionsAsync",
        "methodKey": "RequestReceiverExtensionsAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestReceiverExtensionsCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestReceiverExtensionsCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestReceiverModelSettingsAsync",
        "methodKey": "RequestReceiverModelSettingsAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestReceiverModelSettingsCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverModelSettingsView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverModelSettingsView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestReceiverModelSettingsCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestReceiverPermissionModeAsync",
        "methodKey": "RequestReceiverPermissionModeAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestReceiverPermissionModeCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestReceiverPermissionModeCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestReceiverSessionAsync",
        "methodKey": "RequestReceiverSessionAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestReceiverSessionCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverWorkspaceView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestReceiverSessionCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestReceiverTurnStopAsync",
        "methodKey": "RequestReceiverTurnStopAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestReceiverTurnStopCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverTurnStopView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverTurnStopView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestReceiverTurnStopCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RequestRouteModelOverrideAsync",
        "methodKey": "RequestRouteModelOverrideAsync(System.Guid,HarnessHub.Contracts.Receivers.RequestRouteModelOverrideCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.RouteModelSettingsView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.RouteModelSettingsView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RequestRouteModelOverrideCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RestoreProjectAsync",
        "methodKey": "RestoreProjectAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "ResumeReceiverTurnAsync",
        "methodKey": "ResumeReceiverTurnAsync(System.Guid,HarnessHub.Contracts.Receivers.ResumeReceiverTurnCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Commands.SendMessageResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Commands.SendMessageResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.ResumeReceiverTurnCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RetryReceiverEventAsync",
        "methodKey": "RetryReceiverEventAsync(System.Guid,HarnessHub.Contracts.Receivers.RetryReceiverEventCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverEventFailureView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ReceiverEventFailureView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.RetryReceiverEventCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeAccessTokenAsync",
        "methodKey": "RevokeAccessTokenAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "accessTokenId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeConnectorAsync",
        "methodKey": "RevokeConnectorAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeKeyVaultEntryAsync",
        "methodKey": "RevokeKeyVaultEntryAsync(System.Guid,HarnessHub.Contracts.KeyVault.RevokeKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.RevokeKeyVaultEntryCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeKeyVaultGrantAsync",
        "methodKey": "RevokeKeyVaultGrantAsync(System.Guid,System.Guid,HarnessHub.Contracts.KeyVault.RevokeKeyVaultGrantCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "grantId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.RevokeKeyVaultGrantCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeKeyVaultLeaseAsync",
        "methodKey": "RevokeKeyVaultLeaseAsync(System.Guid,HarnessHub.Contracts.KeyVault.RevokeKeyVaultLeaseCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultUsageRecordView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultUsageRecordView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "usageId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.RevokeKeyVaultLeaseCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeReceiverCredentialAsync",
        "methodKey": "RevokeReceiverCredentialAsync(System.Guid,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "credentialId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RotateKeyVaultEntryAsync",
        "methodKey": "RotateKeyVaultEntryAsync(System.Guid,HarnessHub.Contracts.KeyVault.RotateKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.RotateKeyVaultEntryCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SaveDecisionPresetAsync",
        "methodKey": "SaveDecisionPresetAsync(System.Guid,HarnessHub.Contracts.Decisions.SaveDecisionPresetCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionPresetView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.SaveDecisionPresetCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SaveDecisionProjectRulesAsync",
        "methodKey": "SaveDecisionProjectRulesAsync(System.Guid,HarnessHub.Contracts.Decisions.SaveDecisionProjectRulesCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProjectRulesView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProjectRulesView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.SaveDecisionProjectRulesCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SaveDecisionProviderAsync",
        "methodKey": "SaveDecisionProviderAsync(HarnessHub.Contracts.Decisions.SaveDecisionProviderCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.SaveDecisionProviderCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SaveKeyVaultGrantAsync",
        "methodKey": "SaveKeyVaultGrantAsync(System.Guid,HarnessHub.Contracts.KeyVault.SaveKeyVaultGrantCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.SaveKeyVaultGrantCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SearchBackgroundTasksAsync",
        "methodKey": "SearchBackgroundTasksAsync(System.Guid,System.String)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BackgroundTaskSearchResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BackgroundTaskSearchResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetActiveDecisionProviderAsync",
        "methodKey": "SetActiveDecisionProviderAsync(HarnessHub.Contracts.Decisions.SetActiveDecisionProviderCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionProviderCatalogView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.SetActiveDecisionProviderCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetAgentProjectAccessAsync",
        "methodKey": "SetAgentProjectAccessAsync(System.Guid,System.Guid,HarnessHub.Contracts.Admin.SetAgentProjectAccessCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.OkResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.SetAgentProjectAccessCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetBranchMemberPermissionOverrideAsync",
        "methodKey": "SetBranchMemberPermissionOverrideAsync(System.Guid,HarnessHub.Contracts.Receivers.SetBranchMemberPermissionOverrideCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.BranchPermissionSettingsView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.BranchPermissionSettingsView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.SetBranchMemberPermissionOverrideCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetBranchPermissionDefaultAsync",
        "methodKey": "SetBranchPermissionDefaultAsync(System.Guid,HarnessHub.Contracts.Receivers.SetBranchPermissionDefaultCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.BranchPermissionSettingsView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.BranchPermissionSettingsView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.SetBranchPermissionDefaultCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetConversationReceiverAsync",
        "methodKey": "SetConversationReceiverAsync(System.Guid,HarnessHub.Contracts.Receivers.SetConversationReceiverCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ConversationReceiverView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.ConversationReceiverView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.SetConversationReceiverCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetDecisionServerProxyAsync",
        "methodKey": "SetDecisionServerProxyAsync(HarnessHub.Contracts.Decisions.SetDecisionServerProxyCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionServerProxyView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Decisions.DecisionServerProxyView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Decisions.SetDecisionServerProxyCommand",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetDispatchPausedAsync",
        "methodKey": "SetDispatchPausedAsync(System.Guid,HarnessHub.Contracts.Admin.SetDispatchPausedCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.SetDispatchPausedCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetForegroundBranchesAsync",
        "methodKey": "SetForegroundBranchesAsync(System.Guid,System.Collections.Generic.IReadOnlyList`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task",
        "isTask": true,
        "isVoidTask": true,
        "resultType": null,
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchIds",
            "clrType": "System.Collections.Generic.IReadOnlyList`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetProjectHiddenAsync",
        "methodKey": "SetProjectHiddenAsync(System.Guid,HarnessHub.Contracts.Admin.SetProjectHiddenCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.SetProjectHiddenCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetProjectPinnedAsync",
        "methodKey": "SetProjectPinnedAsync(System.Guid,HarnessHub.Contracts.Admin.SetProjectPinnedCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.SetProjectPinnedCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetSharedMcpEnabledAsync",
        "methodKey": "SetSharedMcpEnabledAsync(System.Guid,HarnessHub.Contracts.Receivers.SetSharedMcpEnabledCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "mcpId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.SetSharedMcpEnabledCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SetSharedSkillEnabledAsync",
        "methodKey": "SetSharedSkillEnabledAsync(System.Guid,HarnessHub.Contracts.Receivers.SetSharedSkillEnabledCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "skillId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.SetSharedSkillEnabledCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SwitchConversationBranchAsync",
        "methodKey": "SwitchConversationBranchAsync(System.Guid,HarnessHub.Contracts.Branches.SwitchConversationBranchCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchesView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.SwitchConversationBranchCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "TestDecisionProviderAsync",
        "methodKey": "TestDecisionProviderAsync(HarnessHub.Contracts.Decisions.TestDecisionProviderRequest)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Decisions.DecisionProviderTestResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Decisions.DecisionProviderTestResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "request",
            "clrType": "HarnessHub.Contracts.Decisions.TestDecisionProviderRequest",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateAgentAsync",
        "methodKey": "UpdateAgentAsync(System.Guid,HarnessHub.Contracts.Admin.UpdateAgentCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.AgentAdminView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.AgentAdminView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.UpdateAgentCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateBrowserPreviewStreamSettingsAsync",
        "methodKey": "UpdateBrowserPreviewStreamSettingsAsync(System.Guid,System.Guid,System.Guid,HarnessHub.Contracts.Receivers.BrowserPreviewStreamSettingsRequest)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.BrowserPreviewStreamState]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.BrowserPreviewStreamState",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "previewId",
            "clrType": "System.Guid",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "settings",
            "clrType": "HarnessHub.Contracts.Receivers.BrowserPreviewStreamSettingsRequest",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateConversationBranchSettingsAsync",
        "methodKey": "UpdateConversationBranchSettingsAsync(System.Guid,System.Guid,HarnessHub.Contracts.Branches.UpdateConversationBranchSettingsCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Branches.ConversationBranchView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Branches.UpdateConversationBranchSettingsCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateKeyVaultEntryAsync",
        "methodKey": "UpdateKeyVaultEntryAsync(System.Guid,HarnessHub.Contracts.KeyVault.UpdateKeyVaultEntryCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.KeyVault.KeyVaultEntryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "entryId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.KeyVault.UpdateKeyVaultEntryCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateProjectAsync",
        "methodKey": "UpdateProjectAsync(System.Guid,HarnessHub.Contracts.Admin.UpdateProjectCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Queries.ProjectView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.UpdateProjectCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateSharedMcpAsync",
        "methodKey": "UpdateSharedMcpAsync(System.Guid,HarnessHub.Contracts.Receivers.UpdateSharedMcpCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedMcpView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "mcpId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.UpdateSharedMcpCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateSharedSkillAsync",
        "methodKey": "UpdateSharedSkillAsync(System.Guid,HarnessHub.Contracts.Receivers.UpdateSharedSkillCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Receivers.SharedSkillView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "skillId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Receivers.UpdateSharedSkillCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateTeamRoleAsync",
        "methodKey": "UpdateTeamRoleAsync(System.Guid,System.String,HarnessHub.Contracts.Admin.UpdateTeamRoleCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamRoleView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.TeamRoleView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "roleKey",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.UpdateTeamRoleCommand",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "UpdateUserCallNameAsync",
        "methodKey": "UpdateUserCallNameAsync(System.Guid,HarnessHub.Contracts.Admin.UpdateUserCallNameCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.UserCallNameView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Admin.UserCallNameView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "teamId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Admin.UpdateUserCallNameCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "VerifyReceiverDirectoryAsync",
        "methodKey": "VerifyReceiverDirectoryAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverDirectoryVerifyQuery)",
        "declaringType": "HarnessHub.Contracts.IAdminService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverDirectoryVerifyView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverDirectoryVerifyView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "connectorId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Receivers.ReceiverDirectoryVerifyQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      }
    ],
    "excludedMethods": [
      {
        "name": "ArchiveTaskConversationAsync",
        "methodKey": "ArchiveTaskConversationAsync(System.Guid,HarnessHub.Contracts.Admin.TaskConversationCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CloseBranchSessionsForRestartAsync",
        "methodKey": "CloseBranchSessionsForRestartAsync()"
      },
      {
        "name": "MarkTaskDirectoryUnavailableAsync",
        "methodKey": "MarkTaskDirectoryUnavailableAsync(System.Guid,HarnessHub.Contracts.Admin.TaskDirectoryUnavailableCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "OpenTaskConversationAsync",
        "methodKey": "OpenTaskConversationAsync(System.Guid,HarnessHub.Contracts.Admin.OpenTaskConversationCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RestoreTaskConversationAsync",
        "methodKey": "RestoreTaskConversationAsync(System.Guid,HarnessHub.Contracts.Admin.TaskConversationCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "SweepBranchSessionsAsync",
        "methodKey": "SweepBranchSessionsAsync()"
      }
    ]
  },
  {
    "key": "queries",
    "contract": "HarnessHub.Contracts.IQueryService",
    "methods": [
      {
        "name": "GetActionOutputsAsync",
        "methodKey": "GetActionOutputsAsync(System.Guid,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ActionOutputsView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ActionOutputsView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "actionId",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBranchMembersAsync",
        "methodKey": "GetBranchMembersAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MembersResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MembersResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetBranchMessagesAsync",
        "methodKey": "GetBranchMessagesAsync(System.Guid,System.Guid,System.String,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "before",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "threadId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetConversationBranchesAsync",
        "methodKey": "GetConversationBranchesAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Branches.ConversationBranchesView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Branches.ConversationBranchesView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetExecutionApprovalAsync",
        "methodKey": "GetExecutionApprovalAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Collaboration.ExecutionApprovalView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Collaboration.ExecutionApprovalView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "approvalId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetExecutionApprovalsAsync",
        "methodKey": "GetExecutionApprovalsAsync(System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Collaboration.ExecutionApprovalView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Collaboration.ExecutionApprovalView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "state",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetFriendClonePreviewAsync",
        "methodKey": "GetFriendClonePreviewAsync(System.Guid,HarnessHub.Contracts.Branches.FriendClonePreviewQuery)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Branches.FriendClonePreviewView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Branches.FriendClonePreviewView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Branches.FriendClonePreviewQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetInboxAsync",
        "methodKey": "GetInboxAsync(System.Guid,System.Int64)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.InboxItemView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.InboxItemView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "after",
            "clrType": "System.Int64",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetInteractionAsync",
        "methodKey": "GetInteractionAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Interactions.InteractionView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Interactions.InteractionView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "interactionId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetInteractionsAsync",
        "methodKey": "GetInteractionsAsync(System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Interactions.InteractionView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Interactions.InteractionView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "state",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMemberStatusAsync",
        "methodKey": "GetMemberStatusAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MemberStatusView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MemberStatusView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "agentId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMembersAsync",
        "methodKey": "GetMembersAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MembersResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MembersResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageAsync",
        "methodKey": "GetMessageAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MessageView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MessageView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "messageId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageBranchContextAsync",
        "methodKey": "GetMessageBranchContextAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Branches.MessageBranchContextView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Branches.MessageBranchContextView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "messageId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageContextAsync",
        "methodKey": "GetMessageContextAsync(System.Guid,System.Guid,System.Boolean,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MessageContextView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MessageContextView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "messageId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "openThread",
            "clrType": "System.Boolean",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessageMarkersAsync",
        "methodKey": "GetMessageMarkersAsync(System.Guid,System.Nullable`1[System.Guid],System.Collections.Generic.IReadOnlyList`1[System.Guid],System.Nullable`1[System.Int64])",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.MessageMarkerPage]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.MessageMarkerPage",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "rootIds",
            "clrType": "System.Collections.Generic.IReadOnlyList`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "afterSequence",
            "clrType": "System.Nullable`1[System.Int64]",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetMessagesAsync",
        "methodKey": "GetMessagesAsync(System.Guid,System.String,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "before",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "threadId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetParticipationContextAsync",
        "methodKey": "GetParticipationContextAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.ParticipationContextView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.ParticipationContextView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetParticipationContextAsync",
        "methodKey": "GetParticipationContextAsync(System.Guid,System.Guid,System.Nullable`1[System.Guid])",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.ParticipationContextView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.ParticipationContextView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "membershipId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "branchId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetProjectsAsync",
        "methodKey": "GetProjectsAsync(System.Boolean)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.ProjectsResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.ProjectsResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 0,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "includeTaskConversations",
            "clrType": "System.Boolean",
            "position": 1,
            "cancellation": false,
            "optional": true,
            "hasDefault": true,
            "defaultValue": "false",
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetProposalAsync",
        "methodKey": "GetProposalAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Collaboration.ProposalView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Collaboration.ProposalView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "proposalId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetProposalsAsync",
        "methodKey": "GetProposalsAsync(System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Collaboration.ProposalView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Collaboration.ProposalView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "state",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetRunTreeAsync",
        "methodKey": "GetRunTreeAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.RunTreeView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.RunTreeView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "runId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetSnapshotAsync",
        "methodKey": "GetSnapshotAsync(System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.ProjectSnapshotView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.ProjectSnapshotView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 1,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTaskAsync",
        "methodKey": "GetTaskAsync(System.Guid,System.Guid)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.TaskDetailView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.TaskDetailView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "taskId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTaskMessagesAsync",
        "methodKey": "GetTaskMessagesAsync(System.Guid,System.Guid,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "groupProjectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "taskId",
            "clrType": "System.Guid",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "before",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetTasksAsync",
        "methodKey": "GetTasksAsync(System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.TaskSummaryView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.TaskSummaryView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "state",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "GetUsageAsync",
        "methodKey": "GetUsageAsync(System.Guid,System.String,System.Nullable`1[System.Guid],System.Boolean)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.UsageSummaryView]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.UsageSummaryView",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "scope",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "scopeId",
            "clrType": "System.Nullable`1[System.Guid]",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "activeOnly",
            "clrType": "System.Boolean",
            "position": 3,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 4,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SearchMessagesAsync",
        "methodKey": "SearchMessagesAsync(System.Guid,System.String,System.String)",
        "declaringType": "HarnessHub.Contracts.IQueryService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageSearchHitView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Queries.PageResult`1[HarnessHub.Contracts.Queries.MessageSearchHitView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "System.String",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cursor",
            "clrType": "System.String",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": true
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      }
    ],
    "excludedMethods": []
  },
  {
    "key": "commands",
    "contract": "HarnessHub.Contracts.ICommandService",
    "methods": [
      {
        "name": "RespondInteractionAsync",
        "methodKey": "RespondInteractionAsync(System.Guid,HarnessHub.Contracts.Interactions.RespondInteractionCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.ICommandService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Interactions.InteractionView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Interactions.InteractionView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Interactions.RespondInteractionCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "RevokeInteractionApprovalAsync",
        "methodKey": "RevokeInteractionApprovalAsync(System.Guid,HarnessHub.Contracts.Interactions.RevokeInteractionApprovalCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.ICommandService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Interactions.InteractionView]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Interactions.InteractionView]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Interactions.RevokeInteractionApprovalCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      },
      {
        "name": "SendMessageAsync",
        "methodKey": "SendMessageAsync(System.Guid,HarnessHub.Contracts.Commands.SendMessageCommand,HarnessHub.Contracts.Commands.CommandOptions)",
        "declaringType": "HarnessHub.Contracts.ICommandService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Commands.SendMessageResult]]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Commands.CommandResult`1[HarnessHub.Contracts.Commands.SendMessageResult]",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "command",
            "clrType": "HarnessHub.Contracts.Commands.SendMessageCommand",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "options",
            "clrType": "HarnessHub.Contracts.Commands.CommandOptions",
            "position": 2,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 3,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      }
    ],
    "excludedMethods": [
      {
        "name": "AcknowledgeInboxAsync",
        "methodKey": "AcknowledgeInboxAsync(System.Guid,HarnessHub.Contracts.Commands.AcknowledgeInboxCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "AdoptResultAsync",
        "methodKey": "AdoptResultAsync(System.Guid,HarnessHub.Contracts.Commands.AdoptResultCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "AnswerTaskAsync",
        "methodKey": "AnswerTaskAsync(System.Guid,HarnessHub.Contracts.Commands.AnswerTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CancelTaskAsync",
        "methodKey": "CancelTaskAsync(System.Guid,HarnessHub.Contracts.Commands.CancelTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ClaimTaskAsync",
        "methodKey": "ClaimTaskAsync(System.Guid,HarnessHub.Contracts.Commands.ClaimTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CompleteTaskAsync",
        "methodKey": "CompleteTaskAsync(System.Guid,HarnessHub.Contracts.Commands.CompleteTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CreateFriendCloneAsync",
        "methodKey": "CreateFriendCloneAsync(System.Guid,HarnessHub.Contracts.Branches.CreateFriendCloneCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CreateInteractionAsync",
        "methodKey": "CreateInteractionAsync(System.Guid,HarnessHub.Contracts.Interactions.CreateInteractionCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CreateProposalAsync",
        "methodKey": "CreateProposalAsync(System.Guid,HarnessHub.Contracts.Collaboration.CreateProposalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CreateSpanAsync",
        "methodKey": "CreateSpanAsync(System.Guid,HarnessHub.Contracts.Commands.CreateSpanCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "CreateTaskAsync",
        "methodKey": "CreateTaskAsync(System.Guid,HarnessHub.Contracts.Commands.CreateTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "DecideExecutionAsync",
        "methodKey": "DecideExecutionAsync(System.Guid,HarnessHub.Contracts.Collaboration.DecideExecutionCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "DecideProposalAsync",
        "methodKey": "DecideProposalAsync(System.Guid,HarnessHub.Contracts.Collaboration.DecideProposalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "DelegateTaskAsync",
        "methodKey": "DelegateTaskAsync(System.Guid,HarnessHub.Contracts.Commands.DelegateTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "FinishInteractionApprovalAsync",
        "methodKey": "FinishInteractionApprovalAsync(System.Guid,HarnessHub.Contracts.Interactions.FinishInteractionApprovalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "FinishRunAsync",
        "methodKey": "FinishRunAsync(System.Guid,HarnessHub.Contracts.Commands.FinishRunCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "HeartbeatAsync",
        "methodKey": "HeartbeatAsync(HarnessHub.Contracts.Commands.HeartbeatCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "MarkRunUnknownAsync",
        "methodKey": "MarkRunUnknownAsync(System.Guid,HarnessHub.Contracts.Commands.MarkRunUnknownCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ProposeHandoffAsync",
        "methodKey": "ProposeHandoffAsync(System.Guid,HarnessHub.Contracts.Commands.ProposeHandoffCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RecordParticipationReceiptAsync",
        "methodKey": "RecordParticipationReceiptAsync(System.Guid,HarnessHub.Contracts.Commands.ParticipationReceiptCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReleaseReceiverAsync",
        "methodKey": "ReleaseReceiverAsync(HarnessHub.Contracts.Receivers.ReceiverReleaseCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReleaseResourcesAsync",
        "methodKey": "ReleaseResourcesAsync(System.Guid,HarnessHub.Contracts.Commands.ReleaseResourcesCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RenewReceiverAsync",
        "methodKey": "RenewReceiverAsync(HarnessHub.Contracts.Receivers.ReceiverRenewCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReportInteractionDeliveryAsync",
        "methodKey": "ReportInteractionDeliveryAsync(System.Guid,HarnessHub.Contracts.Interactions.ReportInteractionDeliveryCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReportReceiverAsync",
        "methodKey": "ReportReceiverAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverReportCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReportTelemetryAsync",
        "methodKey": "ReportTelemetryAsync(System.Guid,HarnessHub.Contracts.Telemetry.RuntimeReport,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RequestExecutionAsync",
        "methodKey": "RequestExecutionAsync(System.Guid,HarnessHub.Contracts.Collaboration.RequestExecutionCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RequestReviewAsync",
        "methodKey": "RequestReviewAsync(System.Guid,HarnessHub.Contracts.Commands.RequestReviewCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ResolveHandoffAsync",
        "methodKey": "ResolveHandoffAsync(System.Guid,HarnessHub.Contracts.Commands.ResolveHandoffCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "RetryTaskAsync",
        "methodKey": "RetryTaskAsync(System.Guid,HarnessHub.Contracts.Commands.RetryTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "ReviseProposalAsync",
        "methodKey": "ReviseProposalAsync(System.Guid,HarnessHub.Contracts.Collaboration.ReviseProposalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "SetSessionTaskAsync",
        "methodKey": "SetSessionTaskAsync(System.Guid,HarnessHub.Contracts.Sessions.SetSessionTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "StartRunAsync",
        "methodKey": "StartRunAsync(System.Guid,HarnessHub.Contracts.Commands.StartRunCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "SubmitArtifactAsync",
        "methodKey": "SubmitArtifactAsync(System.Guid,HarnessHub.Contracts.Commands.SubmitArtifactCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "SubmitReceiverThoughtsAsync",
        "methodKey": "SubmitReceiverThoughtsAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverThoughtsCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "SubmitReviewAsync",
        "methodKey": "SubmitReviewAsync(System.Guid,HarnessHub.Contracts.Commands.SubmitReviewCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "UseInteractionApprovalAsync",
        "methodKey": "UseInteractionApprovalAsync(System.Guid,HarnessHub.Contracts.Interactions.UseInteractionApprovalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "WaitTaskAsync",
        "methodKey": "WaitTaskAsync(System.Guid,HarnessHub.Contracts.Commands.WaitTaskCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "WithdrawExecutionRequestAsync",
        "methodKey": "WithdrawExecutionRequestAsync(System.Guid,HarnessHub.Contracts.Collaboration.WithdrawExecutionRequestCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "WithdrawInteractionAsync",
        "methodKey": "WithdrawInteractionAsync(System.Guid,HarnessHub.Contracts.Interactions.WithdrawInteractionCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      },
      {
        "name": "WithdrawProposalAsync",
        "methodKey": "WithdrawProposalAsync(System.Guid,HarnessHub.Contracts.Collaboration.WithdrawProposalCommand,HarnessHub.Contracts.Commands.CommandOptions)"
      }
    ]
  },
  {
    "key": "meta",
    "contract": "HarnessHub.Contracts.IMetaQuery",
    "methods": [
      {
        "name": "GetMeta",
        "methodKey": "GetMeta()",
        "declaringType": "HarnessHub.Contracts.IMetaQuery",
        "returnType": "HarnessHub.Contracts.MetaView",
        "isTask": false,
        "isVoidTask": false,
        "resultType": null,
        "cachedSync": true,
        "parameters": []
      }
    ],
    "excludedMethods": []
  },
  {
    "key": "application",
    "contract": "HarnessHub.Contracts.IApplicationInfoQuery",
    "methods": [
      {
        "name": "GetApplicationInfo",
        "methodKey": "GetApplicationInfo()",
        "declaringType": "HarnessHub.Contracts.IApplicationInfoQuery",
        "returnType": "HarnessHub.Contracts.ApplicationInfo",
        "isTask": false,
        "isVoidTask": false,
        "resultType": null,
        "cachedSync": true,
        "parameters": []
      }
    ],
    "excludedMethods": []
  },
  {
    "key": "resources",
    "contract": "HarnessHub.Contracts.IReceiverResourceService",
    "methods": [
      {
        "name": "BrowseAsync",
        "methodKey": "BrowseAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverResourceQuery)",
        "declaringType": "HarnessHub.Contracts.IReceiverResourceService",
        "returnType": "System.Threading.Tasks.Task`1[HarnessHub.Contracts.Receivers.ReceiverResourceResult]",
        "isTask": true,
        "isVoidTask": false,
        "resultType": "HarnessHub.Contracts.Receivers.ReceiverResourceResult",
        "cachedSync": false,
        "parameters": [
          {
            "name": "projectId",
            "clrType": "System.Guid",
            "position": 0,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "query",
            "clrType": "HarnessHub.Contracts.Receivers.ReceiverResourceQuery",
            "position": 1,
            "cancellation": false,
            "optional": false,
            "hasDefault": false,
            "defaultValue": null,
            "allowsNull": false
          },
          {
            "name": "cancellationToken",
            "clrType": "System.Threading.CancellationToken",
            "position": 2,
            "cancellation": true,
            "optional": true,
            "hasDefault": true,
            "defaultValue": null,
            "allowsNull": false
          }
        ]
      }
    ],
    "excludedMethods": [
      {
        "name": "SyncAsync",
        "methodKey": "SyncAsync(System.Guid,HarnessHub.Contracts.Receivers.ReceiverResourceSync)"
      }
    ]
  }
]);
