using HarnessHub.Contracts.Admin;
using HarnessHub.Contracts.Branches;
using HarnessHub.Contracts.Commands;
using HarnessHub.Contracts.Decisions;
using HarnessHub.Contracts.KeyVault;
using HarnessHub.Contracts.Queries;
using HarnessHub.Contracts.Receivers;
using HarnessHub.Contracts.Sessions;

namespace HarnessHub.Contracts;

/// <summary>
/// Desktop administration. The dedicated authenticated desktop protocol maps an explicit
/// subset of this interface; Connector HTTP and MCP never expose these administrator powers.
/// </summary>
public interface IAdminService
{
    // Decision configuration is desktop-only. Defaults preserve source compatibility with older clients/test doubles.
    Task<DecisionProviderCatalogView> GetDecisionProviderCatalogAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionProviderCatalogView>> SaveDecisionProviderAsync(SaveDecisionProviderCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionProviderCatalogView>> SetActiveDecisionProviderAsync(SetActiveDecisionProviderCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionProviderCatalogView>> DeleteDecisionProviderAsync(DeleteDecisionProviderCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<DecisionProviderTestResult> TestDecisionProviderAsync(TestDecisionProviderRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<DecisionPresetCatalogView> GetDecisionPresetsAsync(Guid teamId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<DecisionPresetView> GetDecisionPresetAsync(Guid teamId, Guid presetId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionPresetView>> SaveDecisionPresetAsync(Guid teamId, SaveDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionPresetCatalogView>> DeleteDecisionPresetAsync(Guid teamId, Guid presetId, DeleteDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<DecisionProjectRulesView> GetDecisionProjectRulesAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionProjectRulesView>> SaveDecisionProjectRulesAsync(Guid projectId, SaveDecisionProjectRulesCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionPresetImportResult>> ImportDecisionPresetAsync(Guid projectId, ImportDecisionPresetCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<DecisionServerProxyView> GetDecisionServerProxyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");
    Task<CommandResult<DecisionServerProxyView>> SetDecisionServerProxyAsync(SetDecisionServerProxyCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Decision API is unavailable.");

    Task<FriendClonePreviewView> GetFriendClonePreviewAsync(Guid projectId, FriendClonePreviewQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("Friend cloning is unavailable.");

    Task<CommandResult<FriendCloneResult>> CreateFriendCloneAsync(Guid projectId, CreateFriendCloneCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Friend cloning is unavailable.");

    Task<BranchPermissionSettingsView> GetBranchPermissionSettingsAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Branch permission settings are unavailable.");

    Task<CommandResult<BranchPermissionSettingsView>> SetBranchPermissionDefaultAsync(Guid projectId, SetBranchPermissionDefaultCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Branch permission settings are unavailable.");

    Task<CommandResult<BranchPermissionSettingsView>> SetBranchMemberPermissionOverrideAsync(Guid projectId, SetBranchMemberPermissionOverrideCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Branch permission settings are unavailable.");
    Task<IReadOnlyList<ReceiverEventFailureView>> GetReceiverEventFailuresAsync(Guid projectId, Guid? branchId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Receiver event retries are unavailable.");

    Task<CommandResult<ReceiverEventFailureView>> RetryReceiverEventAsync(Guid projectId, RetryReceiverEventCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Receiver event retries are unavailable.");

    /// <summary>Requests interruption of the exact active receiver input; does not reset the native conversation.</summary>
    Task<CommandResult<ReceiverTurnStopView>> RequestReceiverTurnStopAsync(Guid projectId, RequestReceiverTurnStopCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Continues a confirmed interrupted input with one new directed message in the existing conversation; never lifts the old action fence.</summary>
    Task<CommandResult<SendMessageResult>> ResumeReceiverTurnAsync(Guid projectId, ResumeReceiverTurnCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Desktop-only: starts an independent conversation for an existing legacy root task.</summary>
    Task<CommandResult<ProjectView>> OpenTaskConversationAsync(Guid groupProjectId, OpenTaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Cancels active work and archives the card, retaining all history and artifacts.</summary>
    Task<CommandResult<ProjectView>> ArchiveTaskConversationAsync(Guid groupProjectId, TaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Explicitly retries the original directory binding; does not resume task execution.</summary>
    Task<CommandResult<ProjectView>> RestoreTaskConversationAsync(Guid groupProjectId, TaskConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Local file-tree failure latches the conversation read-only in the business service.</summary>
    Task<CommandResult<ProjectView>> MarkTaskDirectoryUnavailableAsync(Guid scopeProjectId, TaskDirectoryUnavailableCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<SharedMcpCatalogView> GetSharedMcpsAsync(Guid teamId, CancellationToken cancellationToken = default);
    Task<CommandResult<SharedMcpView>> CreateSharedMcpAsync(Guid teamId, CreateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<CommandResult<SharedMcpView>> UpdateSharedMcpAsync(Guid mcpId, UpdateSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<CommandResult<SharedMcpView>> SetSharedMcpEnabledAsync(Guid mcpId, SetSharedMcpEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified extension toggles are unavailable.");
    Task<CommandResult<OkResult>> DeleteSharedMcpAsync(Guid mcpId, DeleteSharedMcpCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<SharedSkillCatalogView> GetSharedSkillsAsync(Guid teamId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<SharedSkillDetailView> GetSharedSkillAsync(Guid skillId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<CommandResult<SharedSkillView>> CreateSharedSkillAsync(Guid teamId, CreateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<CommandResult<SharedSkillView>> UpdateSharedSkillAsync(Guid skillId, UpdateSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<CommandResult<SharedSkillView>> SetSharedSkillEnabledAsync(Guid skillId, SetSharedSkillEnabledCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<CommandResult<OkResult>> DeleteSharedSkillAsync(Guid skillId, DeleteSharedSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Unified Skill catalog is unavailable.");
    Task<ReceiverExtensionsView> GetReceiverExtensionsAsync(Guid connectorId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Queues one local SKILL.md add request for a receiver machine. The Hub never reads or writes
    /// that file itself; status stays pending until a receiver reports a result.
    /// </summary>
    Task<CommandResult<ReceiverSkillRequestView>> AddReceiverSkillAsync(Guid connectorId, AddReceiverSkillCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    /// <summary>Requests queued for one connector, newest first; no receiver consumer exists in this repository yet.</summary>
    Task<ReceiverSkillRequestsView> GetReceiverSkillRequestsAsync(Guid connectorId, CancellationToken cancellationToken = default);
    Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverExtensionsAsync(Guid projectId, RequestReceiverExtensionsCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<ReceiverModelSettingsView> GetReceiverModelSettingsAsync(Guid connectorId, CancellationToken cancellationToken = default);
    /// <summary>Request a fresh catalog from the current receiver lease, without needing a conversation.</summary>
    Task<ReceiverModelSettingsView> RefreshReceiverModelCatalogAsync(Guid connectorId, CancellationToken cancellationToken = default);
    Task<CommandResult<ReceiverModelSettingsView>> RequestReceiverModelSettingsAsync(Guid connectorId, RequestReceiverModelSettingsCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    /// <summary>Desktop-only transient observation of a Receiver-owned browser in one conversation branch.</summary>
    Task<IReadOnlyList<BrowserPreviewView>> ListBrowserPreviewsAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser previews are unavailable.");
    Task<BrowserPreviewFrameView?> ReadBrowserPreviewAsync(Guid projectId, Guid branchId, Guid previewId, long afterSequence, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser previews are unavailable.");
    Task<BrowserPreviewStreamState?> UpdateBrowserPreviewStreamSettingsAsync(Guid projectId, Guid branchId, Guid previewId, BrowserPreviewStreamSettingsRequest settings, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser preview streaming is unavailable.");
    /// <summary>conversation-branches.md §5.1: creates an empty branch and switches every member to it atomically.</summary>
    Task<CommandResult<ConversationBranchesView>> CreateConversationBranchAsync(Guid projectId, CreateConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>conversation-branches.md §5.1: switches every member to an existing branch; native sessions are resumed where possible.</summary>
    Task<CommandResult<ConversationBranchesView>> SwitchConversationBranchAsync(Guid projectId, SwitchConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Renames a branch; null title returns to the automatic title. Never affects native sessions.</summary>
    Task<CommandResult<ConversationBranchView>> RenameConversationBranchAsync(Guid projectId, Guid branchId, RenameConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Changes optional user message delivery for one group branch, with branch-version fencing.</summary>
    Task<CommandResult<ConversationBranchView>> UpdateConversationBranchSettingsAsync(Guid projectId, Guid branchId, UpdateConversationBranchSettingsCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Deletes a conversation branch, selecting another or creating an empty branch when the active one is deleted.</summary>
    Task<CommandResult<ConversationBranchesView>> DeleteConversationBranchAsync(Guid projectId, Guid branchId, DeleteConversationBranchCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Hides all public messages currently in one branch; future messages remain visible.</summary>
    Task<CommandResult<ConversationBranchView>> ClearConversationBranchHistoryAsync(Guid projectId, Guid branchId, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Requests a fresh native session for every selected receiver in one branch.</summary>
    Task<CommandResult<ConversationBranchesView>> ReopenConversationBranchSessionsAsync(Guid projectId, Guid branchId, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Preview the friend defaults and catalog without creating or reading a branch.</summary>
    Task<RouteModelSettingsView> GetNewBranchModelSettingsAsync(Guid projectId, Guid membershipId,
        bool refreshCatalog = false, CancellationToken cancellationToken = default);

    Task<RouteModelSettingsView> GetRouteModelSettingsAsync(Guid projectId, Guid membershipId, Guid? branchId = null, CancellationToken cancellationToken = default);

    Task<RouteModelSettingsView> RefreshRouteModelCatalogAsync(Guid projectId, Guid membershipId, Guid? branchId = null, CancellationToken cancellationToken = default);

    /// <summary>Sets (or with null model_id clears) the conversation-only model/effort override of one route.</summary>
    Task<CommandResult<RouteModelSettingsView>> RequestRouteModelOverrideAsync(Guid projectId, RequestRouteModelOverrideCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<ConversationReceiverView> GetConversationReceiverAsync(Guid projectId, Guid membershipId, Guid? branchId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Conversation receiver selection is unavailable.");

    Task<CommandResult<ConversationReceiverView>> SetConversationReceiverAsync(Guid projectId, SetConversationReceiverCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Conversation receiver selection is unavailable.");

    /// <summary>Requests a fresh native session; no Hub history is deleted. Desktop only.</summary>
    Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverSessionAsync(Guid projectId, RequestReceiverSessionCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    /// <summary>Updates permissions on the current native session without clearing history or reopening it.</summary>
    Task<CommandResult<ReceiverWorkspaceView>> RequestReceiverPermissionModeAsync(Guid projectId, RequestReceiverPermissionModeCommand command, CommandOptions options, CancellationToken cancellationToken = default);
    Task<CommandResult<TeamView>> CreateTeamAsync(CreateTeamCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets (null / blank clears) how friends address the local user. Exposed to connectors as
    /// project.user_call_name and as author_name of user-authored messages; emits no event.
    /// </summary>
    Task<CommandResult<UserCallNameView>> UpdateUserCallNameAsync(Guid teamId, UpdateUserCallNameCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> CreateProjectAsync(Guid teamId, CreateProjectCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> OpenDirectConversationAsync(Guid agentId, OpenDirectConversationCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> CreateProjectWithInvitesAsync(Guid teamId, CreateProjectWithInvitesCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<AgentAdminView>> CreateAgentAsync(Guid teamId, CreateAgentCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<AgentAdminView>> UpdateAgentAsync(Guid agentId, UpdateAgentCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ConnectorView>> CreateConnectorAsync(Guid agentId, CreateConnectorCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<IssueAccessTokenResult>> IssueAccessTokenAsync(Guid connectorId, IssueAccessTokenCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<IssueAccessTokenResult>> IssueReceiverPairingAsync(Guid agentId, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Receiver pairing is unavailable.");

    Task<ReceiverDirectoryView> BrowseReceiverDirectoriesAsync(Guid connectorId, ReceiverDirectoryQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Receiver directory browsing is unavailable.");

    Task<ReceiverDirectoryVerifyView> VerifyReceiverDirectoryAsync(Guid connectorId, ReceiverDirectoryVerifyQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Receiver directory verification is unavailable.");

    Task<CommandResult<OkResult>> RevokeAccessTokenAsync(Guid accessTokenId, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<OkResult>> RevokeConnectorAsync(Guid connectorId, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Issues a team receiver credential (docs/contracts/receiver-discovery.md §2); the plaintext is returned once.</summary>
    Task<CommandResult<IssueReceiverCredentialResult>> IssueReceiverCredentialAsync(Guid teamId, IssueReceiverCredentialCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Revokes a receiver credential and deletes its pending / dismissed discoveries.</summary>
    Task<CommandResult<OkResult>> RevokeReceiverCredentialAsync(Guid credentialId, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Creates the friend, connector and access token for an announced receiver in one transaction (§4).</summary>
    Task<CommandResult<AcceptDiscoveredReceiverResult>> AcceptDiscoveredReceiverAsync(Guid discoveryId, AcceptDiscoveredReceiverCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<OkResult>> DismissDiscoveredReceiverAsync(Guid discoveryId, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> SetDispatchPausedAsync(Guid projectId, SetDispatchPausedCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> UpdateProjectAsync(Guid projectId, UpdateProjectCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Archives a group or direct conversation: it leaves every list and connectors get 404, while
    /// its history stays. Rejects a group with an active run (409 ACTIVE_RUN_EXISTS).
    /// </summary>
    Task<CommandResult<ProjectView>> ArchiveProjectAsync(Guid projectId, ArchiveProjectCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Restores an archived conversation; a direct conversation of a deleted friend cannot be restored.</summary>
    Task<CommandResult<ProjectView>> RestoreProjectAsync(Guid projectId, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>"删除会话": hides the list entry only (sets hidden_at, clears pinned_at); messages, members and access stay.</summary>
    Task<CommandResult<ProjectView>> SetProjectHiddenAsync(Guid projectId, SetProjectHiddenCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectView>> SetProjectPinnedAsync(Guid projectId, SetProjectPinnedCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectMembersResult>> AddProjectMembersAsync(Guid projectId, AddProjectMembersCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<ProjectMembersResult>> InviteProjectMembersAsync(Guid projectId, InviteProjectMembersCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<OkResult>> RemoveProjectMemberAsync(Guid projectId, Guid agentId, CommandOptions options, CancellationToken cancellationToken = default);

    Task<CommandResult<OkResult>> SetAgentProjectAccessAsync(Guid projectId, Guid agentId, SetAgentProjectAccessCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>The team's roles (docs/contracts/team-roles.md); built-in roles are seeded for every team.</summary>
    Task<TeamRolesResult> GetTeamRolesAsync(Guid teamId, CancellationToken cancellationToken = default);

    Task<CommandResult<TeamRoleView>> CreateTeamRoleAsync(Guid teamId, CreateTeamRoleCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Renames a role or changes its prompt; never changes any friend's permissions.</summary>
    Task<CommandResult<TeamRoleView>> UpdateTeamRoleAsync(Guid teamId, string roleKey, UpdateTeamRoleCommand command, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Deletes an unused custom role; built-in roles cannot be deleted, a role in use answers ROLE_IN_USE.</summary>
    Task<CommandResult<OkResult>> DeleteTeamRoleAsync(Guid teamId, string roleKey, CommandOptions options, CancellationToken cancellationToken = default);

    /// <summary>Which of these messages carry thoughts (acp-participation §15.2); no text, at most 200 ids.</summary>
    Task<MessageThoughtSummariesResult> GetMessageThoughtSummariesAsync(Guid projectId, IReadOnlyList<Guid> messageIds, CancellationToken cancellationToken = default);

    /// <summary>Latest receivers.work snapshot of every friend in this conversation (receiver-work.md); desktop only.</summary>
    Task<ReceiverWorkListView> GetReceiverWorkAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>Totals for all recorded native turns visible in one conversation branch. Desktop only.</summary>
    Task<BranchUsageView> GetBranchUsageAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Branch usage is unavailable.");

    /// <summary>Completed receiver turns for a single member of a conversation branch. Desktop only.</summary>
    Task<MemberTurnHistoryPage> GetMemberTurnHistoryAsync(Guid projectId, Guid branchId, Guid membershipId,
        MemberTurnHistoryQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Member turn history is unavailable.");

    Task<ChatActivitySnapshotPage> GetChatActivitySnapshotsAsync(Guid projectId, Guid branchId, ChatActivitySnapshotQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Historical chat activity snapshots are not supported by this server.");

    Task<ActivityAttributionPage> GetActivityAttributionsAsync(Guid projectId, Guid branchId, ActivityAttributionQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Activity attribution is not supported by this server.");

    Task<TimelineActivityPage> GetTimelineActivitiesAsync(Guid projectId, Guid branchId, TimelineActivityQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Conversation timeline activity is not supported by this server.");

    /// <summary>receivers.work snapshots of one (non-deleted) branch, e.g. the branch the desktop is browsing; desktop only.</summary>
    Task<ReceiverWorkListView> GetBranchReceiverWorkAsync(Guid projectId, Guid branchId, CancellationToken cancellationToken = default);

    /// <summary>Background tasks recorded in one branch (null = active branch), live running first (receiver-background-tasks.md); desktop only.</summary>
    Task<BackgroundTaskListView> GetBackgroundTasksAsync(Guid projectId, Guid? branchId, CancellationToken cancellationToken = default);

    /// <summary>Retained native tool observations for one stored helper. The exact task identity comes from its branch's background task list.</summary>
    Task<BackgroundTaskHistoryView> GetBackgroundTaskHistoryAsync(Guid projectId, Guid branchId, Guid membershipId,
        string sessionKey, string taskId, CancellationToken cancellationToken = default);

    /// <summary>branch-sessions.md §6.1: the branches currently shown by desktop windows of this conversation (memory only).</summary>
    Task SetForegroundBranchesAsync(Guid projectId, IReadOnlyList<Guid> branchIds, CancellationToken cancellationToken = default);

    /// <summary>branch-sessions.md §5 / §11: every friend's sessions in this conversation with state, foreground and idle deadline; desktop only.</summary>
    Task<BranchSessionListView> GetBranchSessionsAsync(Guid projectId, CancellationToken cancellationToken = default);

    /// <summary>branch-sessions.md §6.3 / §6.4: one maintenance pass (background approval timeout, then idle close); the host runs it periodically.</summary>
    Task<BranchSessionSweepResult> SweepBranchSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>branch-sessions.md BS-7: at host start every open session of a branch-capable route closes (hub_restart).</summary>
    Task<BranchSessionSweepResult> CloseBranchSessionsForRestartAsync(CancellationToken cancellationToken = default);

    /// <summary>Current task and task history of every friend in one branch (null = active branch), current first (session-tasks.md §6); desktop only.</summary>
    Task<SessionTaskListView> GetSessionTasksAsync(Guid projectId, Guid? branchId, CancellationToken cancellationToken = default);

    /// <summary>Background task records of every non-deleted branch whose text contains the query (message-search text rules); desktop only.</summary>
    Task<BackgroundTaskSearchResult> SearchBackgroundTasksAsync(Guid projectId, string query, CancellationToken cancellationToken = default);

    /// <summary>The thinking text under one reply; 404 when there is none.</summary>
    Task<MessageThoughtView> GetMessageThoughtAsync(Guid projectId, Guid messageId, CancellationToken cancellationToken = default);

    /// <summary>Deletes every stored thought of a friend (the profile's 清除已存的思考过程).</summary>
    Task<CommandResult<OkResult>> ClearAgentThoughtsAsync(Guid agentId, CommandOptions options, CancellationToken cancellationToken = default);

    Task<TeamsResult> GetTeamsAsync(CancellationToken cancellationToken = default);

    /// <summary>Archived groups and direct conversations of the team, most recently archived first.</summary>
    Task<ProjectsResult> GetArchivedProjectsAsync(Guid teamId, CancellationToken cancellationToken = default);

    Task<AgentsResult> GetTeamAgentsAsync(Guid teamId, CancellationToken cancellationToken = default);

    /// <summary>Desktop tenant-scoped usage and estimates for registered friends.</summary>
    Task<RequestUsageView> GetRequestUsageAsync(Guid teamId, RequestUsageQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("Request usage is unavailable.");

    Task<UsageDashboardView> GetUsageDashboardAsync(Guid teamId, UsageDashboardQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("The usage dashboard is unavailable.");

    /// <summary>Team friend receiver directory; excludes temporary branch clone connectors.</summary>
    Task<ConnectorsResult> GetTeamConnectorsAsync(Guid teamId, CancellationToken cancellationToken = default);

    Task<ReceiverCredentialsResult> GetReceiverCredentialsAsync(Guid teamId, CancellationToken cancellationToken = default);

    /// <summary>Pending and dismissed discoveries of the team, most recently seen first.</summary>
    Task<DiscoveredReceiversResult> GetDiscoveredReceiversAsync(Guid teamId, CancellationToken cancellationToken = default);

    // Tenant-scoped Key Vault administration. Defaults preserve source compatibility with older clients/test doubles.
    Task<KeyVaultCatalogView> GetKeyVaultCatalogAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<IReadOnlyList<KeyVaultUsernameView>> GetKeyVaultUsernamesAsync(string category, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault usernames are unavailable.");
    Task<KeyVaultEntryView> GetKeyVaultEntryAsync(Guid entryId, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> CreateKeyVaultEntryAsync(CreateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> UpdateKeyVaultEntryAsync(Guid entryId, UpdateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> ApproveKeyVaultEntryAsync(Guid entryId, ApproveKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> RotateKeyVaultEntryAsync(Guid entryId, RotateKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> RevokeKeyVaultEntryAsync(Guid entryId, RevokeKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<OkResult>> DeleteKeyVaultEntryAsync(Guid entryId, DeleteKeyVaultEntryCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> SaveKeyVaultGrantAsync(Guid entryId, SaveKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultEntryView>> RevokeKeyVaultGrantAsync(Guid entryId, Guid grantId, RevokeKeyVaultGrantCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<CommandResult<KeyVaultUsageRecordView>> RevokeKeyVaultLeaseAsync(Guid usageId, RevokeKeyVaultLeaseCommand command, CommandOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<PageResult<KeyVaultUsageRecordView>> GetKeyVaultUsageHistoryAsync(KeyVaultAuditQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");
    Task<PageResult<KeyVaultAccessLogView>> GetKeyVaultAuditLogsAsync(KeyVaultAuditQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException("Key Vault is unavailable.");

    Task<BrowserSiteAuthorizationSetView> GetBrowserSitesAsync(Guid projectId, Guid membershipId, Guid? branchId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser site authorizations are unavailable.");

    Task<CommandResult<BrowserSiteAuthorizationSetView>> SetBrowserSitesAsync(Guid projectId, SetBrowserSitesCommand command, CommandOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Browser site authorizations are unavailable.");
}
