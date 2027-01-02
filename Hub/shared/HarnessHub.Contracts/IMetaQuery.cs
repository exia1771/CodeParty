using System.Text.Json.Serialization;

namespace HarnessHub.Contracts;

public sealed record MetaLimits
{
    [JsonPropertyName("page_default")]
    public required int PageDefault { get; init; }

    [JsonPropertyName("page_max")]
    public required int PageMax { get; init; }

    [JsonPropertyName("team_members")]
    public required int TeamMembers { get; init; }

    [JsonPropertyName("active_runs_per_project")]
    public required int ActiveRunsPerProject { get; init; }

    [JsonPropertyName("root_task_descendants")]
    public required int RootTaskDescendants { get; init; }

    [JsonPropertyName("span_depth")]
    public required int SpanDepth { get; init; }

    [JsonPropertyName("spans_per_run")]
    public required int SpansPerRun { get; init; }

    [JsonPropertyName("command_body_bytes")]
    public required int CommandBodyBytes { get; init; }

    /// <summary>Largest single attachment read from a path on messages.send (acp-participation §16).</summary>
    [JsonPropertyName("attachment_bytes")]
    public int AttachmentBytes { get; init; }

    /// <summary>Largest attachment given inline as data_base64 (decoded size).</summary>
    [JsonPropertyName("inline_attachment_bytes")]
    public int InlineAttachmentBytes { get; init; }

    [JsonPropertyName("attachments_per_message")]
    public int AttachmentsPerMessage { get; init; }

    [JsonPropertyName("staged_attachments_per_message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StagedAttachmentsPerMessage { get; init; }

    [JsonPropertyName("staged_attachment_bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StagedAttachmentBytes { get; init; }

    [JsonPropertyName("staged_total_bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StagedTotalBytes { get; init; }

    [JsonPropertyName("attachment_upload_ttl_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AttachmentUploadTtlSeconds { get; init; }

    /// <summary>Most @branch references on one message (conversation-branches.md §7); 0 from a Hub without branches.</summary>
    [JsonPropertyName("context_branches_per_message")]
    public int ContextBranchesPerMessage { get; init; }

    /// <summary>Total UTF-16 budget of one message's branch transcripts.</summary>
    [JsonPropertyName("branch_context_chars")]
    public int BranchContextChars { get; init; }
}

public sealed record MetaEntriesView
{
    /// <summary>
    /// The Hub build serves the public update manifest. Only returned when the caller opts in
    /// with <c>X-HarnessHub-Updates: 1</c>; older strict clients never see the field.
    /// </summary>
    [JsonPropertyName("updates")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Updates { get; init; }

    /// <summary>Delegation workflows are retired; explicit user work continues in ordinary conversation branches.</summary>
    [JsonPropertyName("delegation_retired")]
    public bool DelegationRetired { get; init; }

    [JsonPropertyName("receiver_workspace_resources")]
    public bool ReceiverWorkspaceResources { get; init; }
    [JsonPropertyName("receiver_browser_previews")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBrowserPreviews { get; init; }
    [JsonPropertyName("receiver_browser_preview_stream")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBrowserPreviewStream { get; init; }
    [JsonPropertyName("receiver_browser_interactive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBrowserInteractive { get; init; }
    [JsonPropertyName("receiver_web_drafts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverWebDrafts { get; init; }
    [JsonPropertyName("receiver_shared_mcp")]
    public bool ReceiverSharedMcp { get; init; }
    [JsonPropertyName("receiver_extensions")]
    public bool ReceiverExtensions { get; init; }
    /// <summary>Unified team-scoped MCP/Skill catalog with persistent enable toggles and on-demand loading.</summary>
    [JsonPropertyName("unified_extensions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UnifiedExtensions { get; init; }
    /// <summary>Messages accept and return structured extension_mentions (id + version snapshots).</summary>
    [JsonPropertyName("message_extension_mentions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MessageExtensionMentions { get; init; }
    /// <summary>Messages accept built-in capability @mentions and project verified author_kind.</summary>
    [JsonPropertyName("builtin_extension_mentions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BuiltinExtensionMentions { get; init; }
    /// <summary>Hub MCP serves the static read-only <c>tool_help</c> guidance tool. Opt-in via <c>X-HarnessHub-Tool-Help: 1</c>.</summary>
    [JsonPropertyName("tool_help")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ToolHelp { get; init; }

    /// <summary>Hub MCP serves the reduced model-facing <c>/mcp/model</c> surface while retaining full <c>/mcp</c>. Opt-in via <c>X-HarnessHub-Model-Mcp: 1</c>.</summary>
    [JsonPropertyName("model_mcp_surface")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ModelMcpSurface { get; init; }
    [JsonPropertyName("task_acceptance_cards")]
    public bool TaskAcceptanceCards { get; init; }
    [JsonPropertyName("interaction_markdown")]
    public bool InteractionMarkdown { get; init; }

    [JsonPropertyName("receiver_model_settings")]
    public bool ReceiverModelSettings { get; init; }
    /// <summary>Lease-scoped intent reads and settings sync without a catalog.</summary>
    [JsonPropertyName("receiver_model_settings_intent_read")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverModelSettingsIntentRead { get; init; }
    /// <summary>Desktop-only catalog refresh for a friend's receiver, independent of a conversation.</summary>
    [JsonPropertyName("receiver_model_catalog_refresh")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverModelCatalogRefresh { get; init; }
    /// <summary>Route (conversation) model overrides in the model-settings sync (receiver-route-model-settings.md).</summary>
    [JsonPropertyName("receiver_route_model_overrides")]
    public bool ReceiverRouteModelOverrides { get; init; }
    /// <summary>Branch-scoped route model override keys and generation-fenced route receipts.</summary>
    [JsonPropertyName("receiver_branch_model_overrides")]
    public bool ReceiverBranchModelOverrides { get; init; }
    /// <summary>Native service tiers in receiver model catalogs and branch-route overrides.</summary>
    [JsonPropertyName("receiver_model_service_tiers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverModelServiceTiers { get; init; }
    [JsonPropertyName("receiver_native_model_defaults")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverNativeModelDefaults { get; init; }
    /// <summary>Conversation branches, branch-bound session generations and @branch context (conversation-branches.md).</summary>
    [JsonPropertyName("conversation_branches")]
    public bool ConversationBranches { get; init; }
    [JsonPropertyName("interaction_operation_approvals")]
    public bool InteractionOperationApprovals { get; init; }
    /// <summary>Session-bound native approval choices and authenticated receiver control context.</summary>
    [JsonPropertyName("interaction_approval_scopes")]
    public bool InteractionApprovalScopes { get; init; }
    [JsonPropertyName("receiver_workspaces")]
    public bool ReceiverWorkspaces { get; init; }
    [JsonPropertyName("conversation_receiver_routing")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConversationReceiverRouting { get; init; }
    [JsonPropertyName("conversation_receiver_workspaces")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConversationReceiverWorkspaces { get; init; }
    [JsonPropertyName("receiver_worktrees")]
    public bool ReceiverWorktrees { get; init; }
    [JsonPropertyName("receiver_work_file_worktrees")]
    public bool ReceiverWorkFileWorktrees { get; init; }
    /// <summary>Read-only connector-scoped workspace intents, independent of inbox and native session readiness.</summary>
    [JsonPropertyName("receiver_workspace_intents")]
    public bool ReceiverWorkspaceIntents { get; init; }
    [JsonPropertyName("receiver_workspace_events")]
    public bool ReceiverWorkspaceEvents { get; init; }
    [JsonPropertyName("receiver_native_prewarm")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverNativePrewarm { get; init; }
    [JsonPropertyName("task_conversations")]
    public bool TaskConversations { get; init; }
    [JsonPropertyName("receiver_turn_controls")]
    public bool ReceiverTurnControls { get; init; }
    [JsonPropertyName("receiver_event_retries")]
    public bool ReceiverEventRetries { get; init; }
    /// <summary>receivers.work sync is served (receiver-work.md).</summary>
    [JsonPropertyName("receiver_work")]
    public bool ReceiverWork { get; init; }

    [JsonPropertyName("receiver_work_unplanned_activity")]
    public bool ReceiverWorkUnplannedActivity { get; init; }

    [JsonPropertyName("session_permission_modes")]
    public bool SessionPermissionModes { get; init; }
    [System.Text.Json.Serialization.JsonPropertyName("live_permission_modes")]
    public bool LivePermissionModes { get; init; }
    [JsonPropertyName("branch_permission_settings")]
    public bool BranchPermissionSettings { get; init; }
    [JsonPropertyName("branch_permission_unified")]
    public bool BranchPermissionUnified { get; init; }

    [JsonPropertyName("turn_steering")]
    public bool TurnSteering { get; init; }
    /// <summary>receivers.work snapshots may carry background_tasks (receiver-background-tasks.md).</summary>
    [JsonPropertyName("receiver_background_tasks")]
    public bool ReceiverBackgroundTasks { get; init; }
    /// <summary>Background subagents in receivers.work may carry their native operation observations.</summary>
    [JsonPropertyName("receiver_background_task_history")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBackgroundTaskHistory { get; init; }

    [JsonPropertyName("receiver_background_task_details")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBackgroundTaskDetails { get; init; }

    [JsonPropertyName("receiver_background_task_targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverBackgroundTaskTargets { get; init; }
    /// <summary>Several branches of one conversation can each run their own session (branch-sessions.md §2).</summary>
    [JsonPropertyName("branch_sessions")]
    public bool BranchSessions { get; init; }
    /// <summary>Inactive branches can record their source message (conversation-branches.md §5).</summary>
    [JsonPropertyName("side_questions")]
    public bool SideQuestions { get; init; }
    /// <summary>Desktop can atomically create and send a side question on its first message (conversation-branches.md §5).</summary>
    [JsonPropertyName("side_question_start")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SideQuestionStart { get; init; }
    /// <summary>Desktop can create a normal branch atomically with its first message.</summary>
    [JsonPropertyName("new_branch_start")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NewBranchStart { get; init; }
    [JsonPropertyName("deferred_group_branch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeferredGroupBranch { get; init; }
    [JsonPropertyName("new_branch_models")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NewBranchModels { get; init; }
    /// <summary>session_tasks.set and plan-based task inference are served (session-tasks.md §2).</summary>
    [JsonPropertyName("session_tasks")]
    public bool SessionTasks { get; init; }
    [JsonPropertyName("http")]
    public required bool Http { get; init; }

    [JsonPropertyName("mcp")]
    public required bool Mcp { get; init; }

    [JsonPropertyName("a2a")]
    public required bool A2a { get; init; }

    [JsonPropertyName("event_stream")]
    public required bool EventStream { get; init; }

    /// <summary>receivers.report / renew / release are served; false until actually delivered.</summary>
    [JsonPropertyName("receiver_reports")]
    public bool ReceiverReports { get; init; }

    /// <summary>GET messages/{message_id} and MCP messages_get are served.</summary>
    [JsonPropertyName("message_lookup")]
    public bool MessageLookup { get; init; }

    /// <summary>GET actions/{action_id}/outputs is served.</summary>
    [JsonPropertyName("action_outputs")]
    public bool ActionOutputs { get; init; }

    /// <summary>POST receivers/announce is served (docs/contracts/receiver-discovery.md).</summary>
    [JsonPropertyName("receiver_discovery")]
    public bool ReceiverDiscovery { get; init; }

    /// <summary>receivers.report accepts a runtime block (acp-participation §15.1).</summary>
    [JsonPropertyName("receiver_runtime")]
    public bool ReceiverRuntime { get; init; }

    /// <summary>
    /// receivers.report.runtime accepts session_usage, the native session's cumulative Token counts
    /// (receiver-runtime-metrics §4.1 / §5.1). Implies receiver_runtime; receivers gate the field on it.
    /// </summary>
    [JsonPropertyName("receiver_session_usage")]
    public bool ReceiverSessionUsage { get; init; }

    /// <summary>
    /// receivers.report.runtime accepts the Phase 2 blocks context.breakdown, turn.outcome and tools
    /// (receiver-runtime-metrics §4.2 / §5.1). Implies receiver_runtime; each block stays optional.
    /// </summary>
    [JsonPropertyName("receiver_runtime_v2")]
    public bool ReceiverRuntimeV2 { get; init; }

    /// <summary>
    /// receivers.report.runtime accepts output_throughput, one sample's output tokens and
    /// elapsed time with its timing basis, scope and token basis (receiver-output-throughput.md).
    /// Implies receiver_runtime; receivers gate the block on it.
    /// </summary>
    [JsonPropertyName("receiver_output_throughput")]
    public bool ReceiverOutputThroughput { get; init; }

    /// <summary>
    /// output_throughput accepts turn_elapsed checkpoints when a new usage snapshot arrives.
    /// Each checkpoint pairs the turn's output so far with elapsed time at observation. Requires
    /// receiver_output_throughput; older Hubs must receive only their supported timing bases.
    /// </summary>
    [JsonPropertyName("receiver_output_throughput_checkpoints")]
    public bool ReceiverOutputThroughputCheckpoints { get; init; }

    /// <summary>
    /// output_throughput accepts scope=call, one model call's pure decode sample. Requires
    /// receiver_output_throughput; older Hubs must receive only turn / session scopes.
    /// </summary>
    [JsonPropertyName("receiver_output_throughput_call")]
    public bool ReceiverOutputThroughputCall { get; init; }

    /// <summary>Optional runtime cost estimates and cache write counters (receiver-cost-estimates.md).</summary>
    [JsonPropertyName("receiver_cost_estimates")]
    public bool ReceiverCostEstimates { get; init; }

    /// <summary>Authenticated connector-level session cost snapshots, retained for the friend's lifetime.</summary>
    [JsonPropertyName("receiver_lifetime_costs")]
    public bool ReceiverLifetimeCosts { get; init; }

    /// <summary>Connector-scoped completed-turn usage sync is available.</summary>
    [JsonPropertyName("receiver_usage_ledger")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverUsageLedger { get; init; }

    [JsonPropertyName("usage_cache_hits")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsageCacheHits { get; init; }

    [JsonPropertyName("receiver_request_usage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverRequestUsage { get; init; }

    [JsonPropertyName("timeline_activities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TimelineActivities { get; init; }

    [JsonPropertyName("flat_message_timeline")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FlatMessageTimeline { get; init; }

    [JsonPropertyName("activity_attributions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ActivityAttributions { get; init; }

    [JsonPropertyName("branch_usage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BranchUsage { get; init; }

    [JsonPropertyName("member_turn_history")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MemberTurnHistory { get; init; }

    [JsonPropertyName("member_turn_snapshots")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MemberTurnSnapshots { get; init; }

    [JsonPropertyName("chat_activity_snapshots")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChatActivitySnapshots { get; init; }

    [JsonPropertyName("chat_activity_snapshot_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChatActivitySnapshotContext { get; init; }

    [JsonPropertyName("receiver_memory_settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverMemorySettings { get; init; }

    [JsonPropertyName("receiver_endpoint_profiles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverEndpointProfiles { get; init; }

    [JsonPropertyName("receiver_directory_verify")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverDirectoryVerify { get; init; }

    [JsonPropertyName("receiver_directory_absolute")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverDirectoryAbsolute { get; init; }

    [JsonPropertyName("receiver_endpoint_wait")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverEndpointWait { get; init; }

    [JsonPropertyName("friend_clones")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FriendClones { get; init; }

    /// <summary>A branch-scoped clone can be relaunched by the desktop session-resume command.</summary>
    [JsonPropertyName("friend_clone_reconnect")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FriendCloneReconnect { get; init; }

    [JsonPropertyName("interaction_forms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InteractionForms { get; init; }

    /// <summary>Model catalogs, selections, receipts and route overrides accept an optional provider (receiver-model-settings.md §Provider).</summary>
    [JsonPropertyName("receiver_model_providers")]
    public bool ReceiverModelProviders { get; init; }

    /// <summary>POST /api/v1/receiver-quotas/sync is served and desktop reads carry quotas (receiver-quotas.md).</summary>
    [JsonPropertyName("receiver_quotas")]
    public bool ReceiverQuotas { get; init; }

    /// <summary>receivers.thoughts is served (acp-participation §15.2).</summary>
    [JsonPropertyName("receiver_thoughts")]
    public bool ReceiverThoughts { get; init; }

    /// <summary>receivers.report accepts error.code agent_upstream_unavailable (acp-participation §4.9).</summary>
    [JsonPropertyName("receiver_upstream_errors")]
    public bool ReceiverUpstreamErrors { get; init; }

    /// <summary>messages.send / messages_send accept attachments and MessageView carries them (acp-participation §16).</summary>
    [JsonPropertyName("message_attachments")]
    public bool MessageAttachments { get; init; }

    [JsonPropertyName("attachment_staging")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AttachmentStaging { get; init; }

    /// <summary>Authenticated HTTP download by visible message ID and attachment ID; no MCP tool.</summary>
    [JsonPropertyName("receiver_message_attachments")]
    public bool ReceiverMessageAttachments { get; init; }

    /// <summary>Opt-in structured system display metadata for cross-end Hub localization.</summary>
    [JsonPropertyName("receiver_display_metadata")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverDisplayMetadata { get; init; }

    /// <summary>Tenant-scoped Key Vault credential metadata, grants and audit ledger. Opt-in via <c>X-HarnessHub-Key-Vault: 1</c>.</summary>
    [JsonPropertyName("key_vault")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyVault { get; init; }

    /// <summary>Desktop administrators can request saved usernames separately from Key Vault metadata.</summary>
    [JsonPropertyName("key_vault_usernames")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyVaultUsernames { get; init; }

    /// <summary>Domain-categorized, HTTPS-origin-bound website account management in Key Vault. Opt-in via <c>X-HarnessHub-Key-Vault-Website-Accounts: 1</c>.</summary>
    [JsonPropertyName("key_vault_website_accounts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyVaultWebsiteAccounts { get; init; }

    /// <summary>Receiver device binding fields on connectors, grants, usage records, and audit logs. Opt-in via <c>X-HarnessHub-Key-Vault-Device-Bindings: 1</c>.</summary>
    [JsonPropertyName("key_vault_device_bindings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeyVaultDeviceBindings { get; init; }

    /// <summary>Friend default receiver connector persisted on <see cref="Admin.AgentAdminView"/> / <see cref="Admin.UpdateAgentCommand"/>. Opt-in via <c>X-HarnessHub-Friend-Default-Connector: 1</c>.</summary>
    [JsonPropertyName("friend_default_connector")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FriendDefaultConnector { get; init; }

    /// <summary>Receivers may report first observed E5 <c>active_turn.native_progress_at</c>. Opt-in via <c>X-HarnessHub-Receiver-Turn-Progress: 1</c>.</summary>
    [JsonPropertyName("receiver_turn_progress")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReceiverTurnProgress { get; init; }

}

public sealed record MetaView
{
    [JsonPropertyName("product_name")]
    public required string ProductName { get; init; }

    [JsonPropertyName("application_version")]
    public required string ApplicationVersion { get; init; }

    [JsonPropertyName("contract_version")]
    public required string ContractVersion { get; init; }

    /// <summary>Stable per data directory; receivers key cursors and sessions by it. Null until served.</summary>
    [JsonPropertyName("hub_instance_id")]
    public Guid? HubInstanceId { get; init; }

    [JsonPropertyName("server_time")]
    public required DateTimeOffset ServerTime { get; init; }

    [JsonPropertyName("entries")]
    public required MetaEntriesView Entries { get; init; }

    [JsonPropertyName("limits")]
    public required MetaLimits Limits { get; init; }

    [JsonPropertyName("ui_capabilities")]
    public required IReadOnlyList<string> UiCapabilities { get; init; }

    [JsonPropertyName("protocol_support")]
    public required IReadOnlyList<string> ProtocolSupport { get; init; }
}

public interface IMetaQuery
{
    MetaView GetMeta();
}
