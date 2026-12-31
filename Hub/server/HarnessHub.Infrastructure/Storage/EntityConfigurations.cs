using System.Text.Json;
using HarnessHub.Contracts.Serialization;
using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HarnessHub.Infrastructure.Storage;

internal static class JsonColumns
{
    private static readonly JsonSerializerOptions Options = new(HarnessJson.Options)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    public static PropertyBuilder<List<T>> HasJsonList<T>(this PropertyBuilder<List<T>> builder)
    {
        var converter = new ValueConverter<List<T>, string>(
            value => JsonSerializer.Serialize(value, Options),
            text => JsonSerializer.Deserialize<List<T>>(text, Options) ?? new List<T>());

        var comparer = new ValueComparer<List<T>>(
            (left, right) => left != null && right != null && left.SequenceEqual(right),
            value => value.Aggregate(0, (hash, item) => HashCode.Combine(hash, ReferenceEquals(item, null) ? 0 : item.GetHashCode())),
            value => value.ToList());

        return builder.HasConversion(converter, comparer);
    }
}

internal sealed class TeamConfiguration : IEntityTypeConfiguration<Team>
{
    public void Configure(EntityTypeBuilder<Team> builder)
    {
        builder.ToTable("teams");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UserCallName).HasColumnName("user_call_name").HasMaxLength(Team.MaxUserCallNameLength);
    }
}

internal sealed class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    public void Configure(EntityTypeBuilder<Project> builder)
    {
        builder.ToTable("projects", table =>
        {
            table.HasCheckConstraint("ck_projects_dispatch_paused", "dispatch_paused IN (0, 1)");
            table.HasCheckConstraint("ck_projects_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
        builder.Property(x => x.ConversationKind)
            .HasColumnName("conversation_kind")
            .HasMaxLength(20)
            .HasDefaultValue("group")
            .IsRequired();
        builder.Property(x => x.DirectAgentId).HasColumnName("direct_agent_id");
        builder.Property(x => x.ReceiversLocked).HasColumnName("receivers_locked").HasDefaultValue(false);
        builder.Property(x => x.GroupProjectId).HasColumnName("group_project_id");
        builder.Property(x => x.RootTaskId).HasColumnName("root_task_id");
        builder.Property(x => x.TaskDescription).HasColumnName("task_description");
        builder.Property(x => x.TaskHistory).HasColumnName("task_history");
        builder.Property(x => x.TaskDirectoryUnavailable).HasColumnName("task_directory_unavailable");
        builder.Property(x => x.TaskArchivedAt).HasColumnName("task_archived_at");
        builder.HasIndex(x => x.GroupProjectId);
        builder.HasIndex(x => x.RootTaskId).IsUnique().HasFilter("root_task_id IS NOT NULL");
        builder.Property(x => x.Repository).HasColumnName("repository").HasMaxLength(500);
        builder.Property(x => x.DefaultBranch).HasColumnName("default_branch").HasMaxLength(200);
        builder.Property(x => x.AvatarRef).HasColumnName("avatar_ref").HasMaxLength(500);
        builder.Property(x => x.DispatchPaused).HasColumnName("dispatch_paused").IsRequired();

        // No model default: new rows always carry the entity value, while the migration fills
        // rows from earlier releases with the policies they already followed.
        builder.Property(x => x.ExecutionApproval).HasColumnName("execution_approval").HasMaxLength(20).IsRequired();
        builder.Property(x => x.ReviewPolicy).HasColumnName("review_policy").HasMaxLength(20).IsRequired();
        builder.Property(x => x.AllowHarnessAcceptanceRequests).HasColumnName("allow_harness_acceptance_requests").HasDefaultValue(true).IsRequired();
        builder.Property(x => x.NotifyUnmentionedMembers).HasColumnName("notify_unmentioned_members").HasDefaultValue(false).IsRequired();
        builder.Property(x => x.IdleCloseMinutes).HasColumnName("idle_close_minutes").HasDefaultValue(30).IsRequired();
        builder.Property(x => x.SwitchHarnessOnBranchView).HasColumnName("switch_harness_on_branch_view").HasDefaultValue(false).IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ArchivedAt).HasColumnName("archived_at");
        builder.Property(x => x.PinnedAt).HasColumnName("pinned_at");
        builder.Property(x => x.HiddenAt).HasColumnName("hidden_at");
        // No foreign key to the branch table: the project row is written first and its initial branch
        // goes in through the Branches navigation within the same SaveChanges.
        builder.Property(x => x.ActiveBranchId).HasColumnName("active_branch_id").IsRequired();
        builder.Property(x => x.BranchRevision).HasColumnName("branch_revision").IsRequired();
        builder.HasMany(x => x.Branches).WithOne().HasForeignKey(branch => branch.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(x => x.Branches).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasIndex(x => x.TeamId);
        builder.HasIndex(x => new { x.TeamId, x.DirectAgentId })
            .IsUnique()
            .HasFilter("direct_agent_id IS NOT NULL");
        builder.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ProjectMemberConfiguration : IEntityTypeConfiguration<ProjectMember>
{
    public void Configure(EntityTypeBuilder<ProjectMember> builder)
    {
        builder.ToTable("project_members");
        builder.HasKey(x => new { x.ProjectId, x.AgentId });
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.AgentId).HasColumnName("agent_id");
        builder.Property(x => x.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(x => x.ParticipationConnectorId).HasColumnName("participation_connector_id");
        builder.Property(x => x.InitialReceiverWorkspace).HasColumnName("initial_receiver_workspace").HasMaxLength(500);
        builder.Property(x => x.ReceiverRoutingAutomatic).HasColumnName("receiver_routing_automatic").HasDefaultValue(false);
        builder.Property(x => x.ReceiverRoutingRevision).HasColumnName("receiver_routing_revision").HasDefaultValue(0L);
        builder.Property(x => x.SessionGeneration).HasColumnName("session_generation").HasDefaultValue(0L);
        builder.Property(x => x.SessionRequestId).HasColumnName("session_request_id");
        builder.Property(x => x.RequestedWorkspace).HasColumnName("requested_workspace").HasMaxLength(500);
        builder.Property(x => x.SessionWorkspaceOverride).HasColumnName("session_workspace_override").HasMaxLength(500);
        builder.Property(x => x.HistoryAfterEventSeq).HasColumnName("history_after_event_seq").HasDefaultValue(0L);
        builder.Property(x => x.WorkspaceReceiptJson).HasColumnName("workspace_receipt_json");
        builder.Property(x => x.ExtensionSelectionJson).HasColumnName("extension_selection_json");
        builder.Property(x => x.BrowserSitesJson).HasColumnName("browser_sites_json");
        builder.Property(x => x.BrowserSitesRevision).HasColumnName("browser_sites_revision").HasDefaultValue(0L);
        builder.Property(x => x.SessionBranchId).HasColumnName("session_branch_id");
        builder.Property(x => x.SessionMode).HasColumnName("session_mode").HasMaxLength(16);
        builder.Property(x => x.PermissionMode).HasColumnName("permission_mode").HasMaxLength(16);
        builder.Property(x => x.PermissionRevision).HasColumnName("permission_revision").HasDefaultValue(0L);
        builder.Property(x => x.SessionClosedAt).HasColumnName("session_closed_at");
        builder.Property(x => x.SessionCloseReason).HasColumnName("session_close_reason").HasMaxLength(32);
        builder.Property(x => x.SessionActivityAt).HasColumnName("session_activity_at");
        builder.Property(x => x.ModelRouteRevision).HasColumnName("model_route_revision").HasDefaultValue(0L);
        builder.Property(x => x.ModelOverrideJson).HasColumnName("model_override_json");
        builder.Property(x => x.ModelRouteReceiptJson).HasColumnName("model_route_receipt_json");
        builder.Property(x => x.JoinedAt).HasColumnName("joined_at").IsRequired();
        builder.Property(x => x.AddedByPrincipalId).HasColumnName("added_by_principal_id").HasMaxLength(128).IsRequired();
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.ProjectId);
        builder.HasIndex(x => x.AgentId);
        builder.HasIndex(x => x.MembershipId).IsUnique();
        builder.HasIndex(x => x.ScopeBranchId);
        builder.Property(x => x.ScopeBranchId).HasColumnName("scope_branch_id");
    }
}

internal sealed class FriendCloneConfiguration : IEntityTypeConfiguration<FriendCloneState>
{
    public void Configure(EntityTypeBuilder<FriendCloneState> builder)
    {
        builder.ToTable("friend_clones");
        builder.HasKey(x => x.AgentId);
        builder.Property(x => x.AgentId).HasColumnName("agent_id");
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(x => x.SourceAgentId).HasColumnName("source_agent_id").IsRequired();
        builder.Property(x => x.SourceMembershipId).HasColumnName("source_membership_id").IsRequired();
        builder.Property(x => x.CloneMembershipId).HasColumnName("clone_membership_id").IsRequired();
        builder.Property(x => x.CreatedByMembershipId).HasColumnName("created_by_membership_id").IsRequired();
        builder.Property(x => x.CreatedByAgentId).HasColumnName("created_by_agent_id").HasMaxLength(64);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.StartState).HasColumnName("start_state").HasMaxLength(16).IsRequired();
        builder.Property(x => x.StartDetail).HasColumnName("start_detail").HasMaxLength(1000);
        builder.Property(x => x.LaunchHostKey).HasColumnName("launch_host_key").HasMaxLength(500);
        builder.Property(x => x.LaunchWorkspace).HasColumnName("launch_workspace").HasMaxLength(500);
        builder.Property(x => x.CloneConnectorId).HasColumnName("clone_connector_id").IsRequired();
        builder.Property(x => x.SourceConnectorId).HasColumnName("source_connector_id").IsRequired();
        builder.Property(x => x.ClaimedByInstanceId).HasColumnName("claimed_by_instance_id");
        builder.Property(x => x.LaunchExpiresAt).HasColumnName("launch_expires_at");
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ProjectId, x.BranchId });
    }
}

internal sealed class FriendCloneNameConfiguration : IEntityTypeConfiguration<FriendCloneName>
{
    public void Configure(EntityTypeBuilder<FriendCloneName> builder)
    {
        builder.ToTable("friend_clone_names");
        builder.HasKey(x => new { x.ProjectId, x.BranchId, x.NameKey });
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.NameKey).HasColumnName("name_key").HasMaxLength(200);
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ParticipationReceiptConfiguration : IEntityTypeConfiguration<ParticipationReceipt>
{
    public void Configure(EntityTypeBuilder<ParticipationReceipt> builder)
    {
        builder.ToTable("participation_receipts");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(x => x.ContextVersion).HasColumnName("context_version").HasMaxLength(128).IsRequired();
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(32).IsRequired();
        builder.Property(x => x.Detail).HasColumnName("detail").HasMaxLength(2000);
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasIndex(x => new { x.ProjectId, x.MembershipId, x.ConnectorId }).IsUnique();
        builder.HasOne<ProjectMember>()
            .WithMany()
            .HasForeignKey(x => new { x.ProjectId, x.AgentId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InteractionConfiguration : IEntityTypeConfiguration<Interaction>
{
    public void Configure(EntityTypeBuilder<Interaction> builder)
    {
        builder.ToTable("interactions", table =>
        {
            table.HasCheckConstraint("ck_interactions_version", "version >= 1");
            table.HasCheckConstraint("ck_interactions_state", "state IN ('pending', 'answered', 'closed')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.MessageId).HasColumnName("message_id").IsRequired();
        builder.Property(x => x.RequesterAgentId).HasColumnName("requester_agent_id").IsRequired();
        builder.Property(x => x.RequesterConnectorId).HasColumnName("requester_connector_id").IsRequired();
        builder.Property(x => x.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
        builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Body).HasColumnName("body");
        builder.Property(x => x.BodyFormat).HasColumnName("body_format").HasMaxLength(16).HasDefaultValue("plain").IsRequired();
        builder.Property(x => x.AcceptanceJson).HasColumnName("acceptance_json");
        builder.Property(x => x.OptionsJson).HasColumnName("options_json").IsRequired();
        builder.Property(x => x.StepsJson).HasColumnName("steps_json");
        builder.Property(x => x.ResponseStepAnswersJson).HasColumnName("response_step_answers_json");
        builder.Property(x => x.MinSelections).HasColumnName("min_selections");
        builder.Property(x => x.MaxSelections).HasColumnName("max_selections");
        builder.Property(x => x.AllowText).HasColumnName("allow_text").IsRequired();
        builder.Property(x => x.ActionJson).HasColumnName("action_json");
        builder.Property(x => x.ReceiverContextJson).HasColumnName("receiver_context_json");
        builder.Property(x => x.ApprovalOptionsJson).HasColumnName("approval_options_json").HasDefaultValue("[]").IsRequired();
        builder.Property(x => x.OperationContextJson).HasColumnName("operation_context_json");
        builder.Property(x => x.ActivitySourceEventId).HasColumnName("activity_source_event_id");
        builder.Property(x => x.OperationState).HasColumnName("operation_state");
        builder.Property(x => x.OperationActionsJson).HasColumnName("operation_actions_json").HasDefaultValue("{}").IsRequired();
        builder.Property(x => x.NativeRef).HasColumnName("native_ref").HasMaxLength(256).IsRequired();
        builder.Property(x => x.TaskId).HasColumnName("task_id");
        builder.Property(x => x.RunId).HasColumnName("run_id");
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
        builder.Property(x => x.CloseReason).HasColumnName("close_reason").HasMaxLength(32);
        builder.Property(x => x.CloseDetail).HasColumnName("close_detail").HasMaxLength(2000);
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
        builder.Property(x => x.ClosedAt).HasColumnName("closed_at");
        builder.Property(x => x.ResponseDecision).HasColumnName("response_decision").HasMaxLength(16);
        builder.Property(x => x.ResponseApprovalOptionId).HasColumnName("response_approval_option_id").HasMaxLength(64);
        builder.Property(x => x.ResponseOptionIds).HasColumnName("response_option_ids_json").IsRequired().HasJsonList();
        builder.Property(x => x.ResponseText).HasColumnName("response_text");
        builder.Property(x => x.AnsweredBy).HasColumnName("answered_by").HasMaxLength(128);
        builder.Property(x => x.AnsweredAt).HasColumnName("answered_at");
        builder.Property(x => x.DeliveryState).HasColumnName("delivery_state").HasMaxLength(32);
        builder.Property(x => x.DeliveryDetail).HasColumnName("delivery_detail").HasMaxLength(2000);
        builder.Property(x => x.DeliveryUpdatedAt).HasColumnName("delivery_updated_at");
        builder.Ignore(x => x.IsPending);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.MessageId).IsUnique();
        builder.HasIndex(x => new { x.ProjectId, x.CreatedAt, x.Id });
        builder.HasIndex(x => new { x.ProjectId, x.RequesterConnectorId, x.State });
    }
}

internal sealed class TaskProposalConfiguration : IEntityTypeConfiguration<TaskProposal>
{
    public void Configure(EntityTypeBuilder<TaskProposal> builder)
    {
        builder.ToTable("task_proposals", table =>
        {
            table.HasCheckConstraint("ck_task_proposals_version", "version >= 1");
            table.HasCheckConstraint("ck_task_proposals_revision", "revision >= 1");
            table.HasCheckConstraint(
                "ck_task_proposals_state",
                "state IN ('pending', 'confirmed', 'declined', 'withdrawn')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.MessageId).HasColumnName("message_id").IsRequired();
        builder.Property(x => x.ProposerAgentId).HasColumnName("proposer_agent_id").IsRequired();
        builder.Property(x => x.ProposerPrincipalId).HasColumnName("proposer_principal_id").HasMaxLength(128).IsRequired();
        builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Description).HasColumnName("description").IsRequired();
        builder.Property(x => x.Acceptance).HasColumnName("acceptance_json").IsRequired().HasJsonList();
        builder.Property(x => x.SuggestedExecutorAgentId).HasColumnName("suggested_executor_agent_id");
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Revision).HasColumnName("revision").IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.TaskId).HasColumnName("task_id");
        builder.Property(x => x.ExecutionApprovalId).HasColumnName("execution_approval_id");
        builder.Property(x => x.DecisionNote).HasColumnName("decision_note").HasMaxLength(2000);
        builder.Property(x => x.DecidedAt).HasColumnName("decided_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Ignore(x => x.IsPending);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.ProposerAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.MessageId).IsUnique();
        builder.HasIndex(x => new { x.ProjectId, x.CreatedAt, x.Id });
    }
}

internal sealed class ExecutionApprovalConfiguration : IEntityTypeConfiguration<ExecutionApproval>
{
    public void Configure(EntityTypeBuilder<ExecutionApproval> builder)
    {
        builder.ToTable("execution_approvals", table =>
        {
            table.HasCheckConstraint("ck_execution_approvals_version", "version >= 1");
            table.HasCheckConstraint("ck_execution_approvals_source", "source IN ('request', 'proposal')");
            table.HasCheckConstraint(
                "ck_execution_approvals_state",
                "state IN ('pending', 'approved', 'rejected', 'withdrawn', 'closed')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.ExecutorAgentId).HasColumnName("executor_agent_id").IsRequired();
        builder.Property(x => x.RequestedByAgentId).HasColumnName("requested_by_agent_id");
        builder.Property(x => x.MessageId).HasColumnName("message_id");
        builder.Property(x => x.Source).HasColumnName("source").HasMaxLength(16).IsRequired();
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Note).HasColumnName("note").HasMaxLength(2000);
        builder.Property(x => x.DecisionNote).HasColumnName("decision_note").HasMaxLength(2000);
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.DecidedAt).HasColumnName("decided_at");
        builder.Ignore(x => x.IsPending);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.ExecutorAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ProjectId, x.CreatedAt, x.Id });
        builder.HasIndex(x => new { x.TaskId, x.ExecutorAgentId });

        // One open request per executor and task; repeated requests return the pending one.
        builder.HasIndex(x => new { x.TaskId, x.ExecutorAgentId }, "ux_execution_approvals_pending")
            .IsUnique()
            .HasFilter("state = 'pending'");
    }
}

internal sealed class AgentConfiguration : IEntityTypeConfiguration<Agent>
{
    public void Configure(EntityTypeBuilder<Agent> builder)
    {
        builder.ToTable("agents", table =>
        {
            table.HasCheckConstraint("ck_agents_archived", "archived IN (0, 1)");
            table.HasCheckConstraint("ck_agents_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(80).IsRequired();
        builder.Property(x => x.Role).HasColumnName("role").HasMaxLength(40).IsRequired();
        builder.Property(x => x.RoleDisplayName).HasColumnName("role_display_name").HasMaxLength(TeamRole.MaxDisplayNameLength);
        builder.Property(x => x.RolePrompt).HasColumnName("role_prompt").HasDefaultValue(string.Empty).IsRequired();
        builder.Property(x => x.RoleVersion).HasColumnName("role_version").HasDefaultValue(0).IsRequired();
        builder.Property(x => x.Responsibilities).HasColumnName("responsibilities").IsRequired();
        builder.Property(x => x.AvatarRef).HasColumnName("avatar_ref").HasMaxLength(500);
        builder.Property(x => x.Permissions).HasColumnName("permissions_json").IsRequired().HasJsonList();
        builder.Property(x => x.Archived).HasColumnName("archived").IsRequired();
        // Existing rows get 1 from the migration's column default; new rows always write the entity value.
        builder.Property(x => x.ShowThoughts).HasColumnName("show_thoughts").IsRequired();
        builder.Property(x => x.DefaultConnectorId).HasColumnName("default_connector_id");
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.TeamId);
    }
}

internal sealed class ConnectorConfiguration : IEntityTypeConfiguration<Connector>
{
    public void Configure(EntityTypeBuilder<Connector> builder)
    {
        builder.ToTable("connectors");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.ProjectAllowlist).HasColumnName("project_allowlist_json").IsRequired().HasJsonList();
        builder.Property(x => x.EntryType).HasColumnName("entry_type").HasMaxLength(60).IsRequired();
        builder.Property(x => x.Capabilities).HasColumnName("capabilities_json").IsRequired().HasJsonList();
        builder.Property(x => x.HarnessName).HasColumnName("harness_name").HasMaxLength(200);
        builder.Property(x => x.HarnessVersion).HasColumnName("harness_version").HasMaxLength(100);
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(64);
        builder.Property(x => x.LocalWorkspaceRoot).HasColumnName("local_workspace_root").HasMaxLength(500);
        builder.Property(x => x.LastSeenAt).HasColumnName("last_seen_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.AgentId);
    }
}

internal sealed class AccessTokenConfiguration : IEntityTypeConfiguration<AccessToken>
{
    public void Configure(EntityTypeBuilder<AccessToken> builder)
    {
        builder.ToTable("access_tokens");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(x => x.TokenDigest).HasColumnName("token_digest").HasMaxLength(128).IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.HasIndex(x => x.TokenDigest).IsUnique();
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class TeamRoleConfiguration : IEntityTypeConfiguration<TeamRole>
{
    public void Configure(EntityTypeBuilder<TeamRole> builder)
    {
        builder.ToTable("team_roles", table =>
        {
            table.HasCheckConstraint("ck_team_roles_version", "version >= 1");
        });

        // (team_id, role_key) is the key; display names are unique per team as well.
        builder.HasKey(x => new { x.TeamId, x.RoleKey });
        builder.Property(x => x.TeamId).HasColumnName("team_id");
        builder.Property(x => x.RoleKey).HasColumnName("role_key").HasMaxLength(40);
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(TeamRole.MaxDisplayNameLength).IsRequired();
        builder.Property(x => x.Prompt).HasColumnName("prompt").IsRequired();
        builder.Property(x => x.Permissions)
            .HasJsonList()
            .HasColumnName("permissions")
            .HasMaxLength(TeamRole.MaxPermissionsJsonLength)
            .IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasIndex(x => new { x.TeamId, x.DisplayName }).IsUnique();
        builder.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> builder)
    {
        builder.ToTable("messages");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.AuthorPrincipalId).HasColumnName("author_principal_id").HasMaxLength(128).IsRequired();
        builder.Property(x => x.AuthorAgentId).HasColumnName("author_agent_id");
        builder.Property(x => x.AuthorKind).HasColumnName("author_kind").HasMaxLength(20);
        builder.Property(x => x.AuthorConnectorName).HasColumnName("author_connector_name").HasMaxLength(200);
        builder.Property(x => x.ParentMessageId).HasColumnName("parent_message_id");
        builder.Property(x => x.ReplyToMessageId).HasColumnName("reply_to_message_id");
        builder.Property(x => x.TaskId).HasColumnName("task_id");
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(40).IsRequired();
        builder.Property(x => x.Body).HasColumnName("body").IsRequired();
        builder.Property(x => x.InteractionId).HasColumnName("interaction_id");
        builder.Property(x => x.ProposalId).HasColumnName("proposal_id");
        builder.Property(x => x.ExecutionApprovalId).HasColumnName("execution_approval_id");
        builder.Property(x => x.Mentions).HasColumnName("mentions_json").IsRequired().HasJsonList();
        builder.Property(x => x.ClientMessageId).HasColumnName("client_message_id").HasMaxLength(128).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(x => x.ContextBranchIds).HasColumnName("context_branch_ids_json").HasConversion(
            new ValueConverter<List<Guid>?, string?>(
                value => value == null ? null : JsonSerializer.Serialize(value, (JsonSerializerOptions?)null),
                text => text == null ? null : JsonSerializer.Deserialize<List<Guid>>(text, (JsonSerializerOptions?)null)),
            new ValueComparer<List<Guid>?>(
                (left, right) => left == null ? right == null : right != null && left.SequenceEqual(right),
                value => value == null ? 0 : value.Aggregate(0, (hash, item) => HashCode.Combine(hash, item.GetHashCode())),
                value => value == null ? null : value.ToList()));
        builder.Property(x => x.ExtensionMentionsJson).HasColumnName("extension_mentions_json");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        // No foreign key: the branch is assigned in the same write transaction by the only creation path
        // (conversation-branches.md §3), and synthetic test/import rows may predate their branch row.
        builder.HasIndex(x => new { x.ProjectId, x.BranchId, x.CreatedAt, x.Id });
        builder.HasOne<Message>().WithMany().HasForeignKey(x => x.ParentMessageId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ProjectId, x.CreatedAt, x.Id });
        builder.HasIndex(x => new { x.ParentMessageId, x.CreatedAt, x.Id });
        builder.HasIndex(x => new { x.ProjectId, x.AuthorPrincipalId, x.ClientMessageId }).IsUnique();
    }
}

internal sealed class TaskItemConfiguration : IEntityTypeConfiguration<TaskItem>
{
    public void Configure(EntityTypeBuilder<TaskItem> builder)
    {
        builder.ToTable("tasks", table =>
        {
            table.HasCheckConstraint("ck_tasks_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.ParentTaskId).HasColumnName("parent_task_id");
        builder.Property(x => x.RootTaskId).HasColumnName("root_task_id").IsRequired();
        builder.Property(x => x.Title).HasColumnName("title").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Description).HasColumnName("description").IsRequired();
        builder.Property(x => x.Acceptance).HasColumnName("acceptance_json").IsRequired().HasJsonList();
        builder.Property(x => x.OwnerAgentId).HasColumnName("owner_agent_id");
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(40).IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.BlockingReason).HasColumnName("blocking_reason").HasMaxLength(200);
        builder.Property(x => x.CurrentArtifactId).HasColumnName("current_artifact_id");
        builder.Property(x => x.RequiredChecks).HasColumnName("required_checks_json").IsRequired().HasJsonList();
        builder.Property(x => x.CreatedBy).HasColumnName("created_by").HasMaxLength(128).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ArchivedAt).HasColumnName("archived_at");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.ParentTaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.RootTaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.OwnerAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.ProjectId, x.State });
        builder.HasIndex(x => x.RootTaskId);
        builder.HasIndex(x => x.ParentTaskId);
    }
}

internal sealed class TaskDependencyConfiguration : IEntityTypeConfiguration<TaskDependency>
{
    public void Configure(EntityTypeBuilder<TaskDependency> builder)
    {
        builder.ToTable("task_dependencies");
        builder.HasKey(x => new { x.TaskId, x.DependsOnId });
        builder.Property(x => x.TaskId).HasColumnName("task_id");
        builder.Property(x => x.DependsOnId).HasColumnName("depends_on_id");
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.DependsOnId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class TaskWaitConfiguration : IEntityTypeConfiguration<TaskWait>
{
    public void Configure(EntityTypeBuilder<TaskWait> builder)
    {
        builder.ToTable("task_waits");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.Question).HasColumnName("question").IsRequired();
        builder.Property(x => x.TargetAgentId).HasColumnName("target_agent_id").IsRequired();
        builder.Property(x => x.Answer).HasColumnName("answer");
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(40).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.AnsweredAt).HasColumnName("answered_at");
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.TargetAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.TaskId);
    }
}

internal sealed class RunConfiguration : IEntityTypeConfiguration<Run>
{
    public void Configure(EntityTypeBuilder<Run> builder)
    {
        builder.ToTable("runs", table =>
        {
            table.HasCheckConstraint("ck_runs_attempt", "attempt_number >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.ReporterConnectorId).HasColumnName("reporter_connector_id").IsRequired();
        builder.Property(x => x.AttemptNumber).HasColumnName("attempt_number").IsRequired();
        builder.Property(x => x.ExecutionState).HasColumnName("execution_state").HasMaxLength(40).IsRequired();
        builder.Property(x => x.ExternalReference).HasColumnName("external_reference").HasMaxLength(500);
        builder.Property(x => x.ResourceId).HasColumnName("resource_id").HasMaxLength(128);
        builder.Property(x => x.BaseArtifactId).HasColumnName("base_artifact_id");
        builder.Property(x => x.ConfirmationSource).HasColumnName("confirmation_source").HasMaxLength(20);
        builder.Property(x => x.StartedAt).HasColumnName("started_at");
        builder.Property(x => x.EndedAt).HasColumnName("ended_at");
        builder.Property(x => x.PublicSummary).HasColumnName("public_summary");
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ReporterConnectorId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Artifact>().WithMany().HasForeignKey(x => x.BaseArtifactId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.TaskId, x.AttemptNumber }).IsUnique();
        builder.HasIndex(x => x.TaskId).IsUnique()
            .HasFilter("\"execution_state\" IN ('Accepted', 'Running', 'CancelRequested', 'Unknown')")
            .HasDatabaseName("ux_runs_active_task");
    }
}

internal sealed class HandoffConfiguration : IEntityTypeConfiguration<Handoff>
{
    public void Configure(EntityTypeBuilder<Handoff> builder)
    {
        builder.ToTable("handoffs", table =>
        {
            table.HasCheckConstraint("ck_handoffs_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.FromAgentId).HasColumnName("from_agent_id").IsRequired();
        builder.Property(x => x.ToAgentId).HasColumnName("to_agent_id").IsRequired();
        builder.Property(x => x.Context).HasColumnName("context_json").IsRequired()
            .HasConversion(
                value => JsonSerializer.Serialize(value, HarnessJson.Options),
                text => JsonSerializer.Deserialize<string>(text, HarnessJson.Options) ?? string.Empty);
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(40).IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ResolvedAt).HasColumnName("resolved_at");
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.FromAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.ToAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.TaskId).IsUnique()
            .HasFilter("\"state\" = 'Pending'")
            .HasDatabaseName("ux_handoffs_pending_task");
    }
}

internal sealed class ArtifactConfiguration : IEntityTypeConfiguration<Artifact>
{
    public void Configure(EntityTypeBuilder<Artifact> builder)
    {
        builder.ToTable("artifacts");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.RunId).HasColumnName("run_id").IsRequired();
        builder.Property(x => x.RevisionDigest).HasColumnName("revision_digest").HasMaxLength(200).IsRequired();
        builder.Property(x => x.BaseRevision).HasColumnName("base_revision").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Repository).HasColumnName("repository").HasMaxLength(500);
        builder.Property(x => x.Location).HasColumnName("location").HasMaxLength(1000).IsRequired();
        builder.Property(x => x.Evidence).HasColumnName("evidence_json").IsRequired().HasJsonList();
        builder.Property(x => x.Summary).HasColumnName("summary").HasMaxLength(4000);
        builder.Property(x => x.OpenItems).HasColumnName("open_items_json").IsRequired().HasJsonList();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.TaskId);
    }
}

internal sealed class ReviewConfiguration : IEntityTypeConfiguration<Review>
{
    public void Configure(EntityTypeBuilder<Review> builder)
    {
        builder.ToTable("reviews", table =>
        {
            table.HasCheckConstraint("ck_reviews_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(x => x.ArtifactId).HasColumnName("artifact_id").IsRequired();
        builder.Property(x => x.ReviewerAgentId).HasColumnName("reviewer_agent_id").IsRequired();
        builder.Property(x => x.SelfReview).HasColumnName("self_review").IsRequired();
        builder.Property(x => x.State).HasColumnName("state").HasMaxLength(40).IsRequired();
        builder.Property(x => x.Verdict).HasColumnName("verdict").HasMaxLength(40);
        builder.Property(x => x.Findings).HasColumnName("findings_json").IsRequired().HasJsonList();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.SubmittedAt).HasColumnName("submitted_at");
        builder.HasOne<TaskItem>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Artifact>().WithMany().HasForeignKey(x => x.ArtifactId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.ReviewerAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.TaskId, x.ArtifactId });
    }
}

internal sealed class ExecutionSpanConfiguration : IEntityTypeConfiguration<ExecutionSpan>
{
    public void Configure(EntityTypeBuilder<ExecutionSpan> builder)
    {
        builder.ToTable("execution_spans", table =>
        {
            table.HasCheckConstraint("ck_spans_latest_seq", "latest_seq >= 0");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.RunId).HasColumnName("run_id").IsRequired();
        builder.Property(x => x.ParentSpanId).HasColumnName("parent_span_id");
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(20).IsRequired();
        builder.Property(x => x.Label).HasColumnName("label").HasMaxLength(200).IsRequired();
        builder.Property(x => x.ExternalReference).HasColumnName("external_reference").HasMaxLength(500);
        builder.Property(x => x.LatestSeq).HasColumnName("latest_seq").IsRequired();
        builder.Property(x => x.LatestReportJson).HasColumnName("latest_report_json");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ExecutionSpan>().WithMany().HasForeignKey(x => x.ParentSpanId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.RunId, x.ParentSpanId });
        builder.HasIndex(x => x.RunId).IsUnique()
            .HasFilter("\"kind\" = 'Root'")
            .HasDatabaseName("ux_spans_root_run");
    }
}

internal sealed class TelemetryReportConfiguration : IEntityTypeConfiguration<TelemetryReport>
{
    public void Configure(EntityTypeBuilder<TelemetryReport> builder)
    {
        builder.ToTable("telemetry_reports", table =>
        {
            table.HasCheckConstraint("ck_telemetry_seq", "seq >= 1");
        });
        builder.HasKey(x => new { x.SpanId, x.Seq });
        builder.Property(x => x.SpanId).HasColumnName("span_id");
        builder.Property(x => x.Seq).HasColumnName("seq");
        builder.Property(x => x.ReportId).HasColumnName("report_id").IsRequired();
        builder.Property(x => x.CanonicalHash).HasColumnName("canonical_hash").HasMaxLength(64).IsRequired();
        builder.Property(x => x.ReportJson).HasColumnName("report_json").IsRequired();
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.HasIndex(x => x.ReportId).IsUnique();
        builder.HasOne<ExecutionSpan>().WithMany().HasForeignKey(x => x.SpanId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class UsageGroupConfiguration : IEntityTypeConfiguration<UsageGroup>
{
    public void Configure(EntityTypeBuilder<UsageGroup> builder)
    {
        builder.ToTable("usage_groups");
        builder.HasKey(x => new { x.ProjectId, x.UsageGroupId });
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.UsageGroupId).HasColumnName("usage_group_id").HasMaxLength(128);
        builder.Property(x => x.OwnerSpanId).HasColumnName("owner_span_id").IsRequired();
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ExecutionSpan>().WithMany().HasForeignKey(x => x.OwnerSpanId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class EventRecordConfiguration : IEntityTypeConfiguration<EventRecord>
{
    public void Configure(EntityTypeBuilder<EventRecord> builder)
    {
        builder.ToTable("events");
        builder.HasKey(x => x.Seq);
        builder.Property(x => x.Seq).HasColumnName("seq").ValueGeneratedOnAdd();
        builder.Property(x => x.EventId).HasColumnName("event_id").IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.Type).HasColumnName("type").HasMaxLength(80).IsRequired();
        builder.Property(x => x.EntityId).HasColumnName("entity_id").IsRequired();
        builder.Property(x => x.EntityVersion).HasColumnName("entity_version");
        builder.Property(x => x.PayloadJson).HasColumnName("payload_json").IsRequired();
        builder.Property(x => x.CausedByCommandId).HasColumnName("caused_by_command_id");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasIndex(x => x.EventId).IsUnique();
        builder.HasIndex(x => new { x.ProjectId, x.Seq });
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class InboxEntryConfiguration : IEntityTypeConfiguration<InboxEntry>
{
    public void Configure(EntityTypeBuilder<InboxEntry> builder)
    {
        builder.ToTable("inbox");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.RecipientAgentId).HasColumnName("recipient_agent_id").IsRequired();
        builder.Property(x => x.EventSeq).HasColumnName("event_seq").IsRequired();
        builder.Property(x => x.MembershipId).HasColumnName("membership_id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.AcknowledgedAt).HasColumnName("acknowledged_at");
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.HasIndex(x => new { x.RecipientAgentId, x.EventSeq }).IsUnique();
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.RecipientAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EventRecord>().WithMany().HasForeignKey(x => x.EventSeq).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CommandRecordConfiguration : IEntityTypeConfiguration<CommandRecord>
{
    public void Configure(EntityTypeBuilder<CommandRecord> builder)
    {
        builder.ToTable("commands");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.PrincipalId).HasColumnName("principal_id").HasMaxLength(128).IsRequired();
        builder.Property(x => x.Operation).HasColumnName("operation").HasMaxLength(80).IsRequired();
        builder.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128).IsRequired();
        builder.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
        builder.Property(x => x.ResponseJson).HasColumnName("response_json").IsRequired();
        builder.Property(x => x.EventCursor).HasColumnName("event_cursor").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.EntityKind).HasColumnName("entity_kind").HasMaxLength(32);
        builder.Property(x => x.EntityId).HasColumnName("entity_id");
        builder.HasIndex(x => new { x.PrincipalId, x.IdempotencyKey }).IsUnique();
        // Each heartbeat prunes expired renewals while holding the tenant's single writer.
        builder.HasIndex(x => new { x.PrincipalId, x.CreatedAt })
            .HasFilter("operation = 'receivers.renew'")
            .HasDatabaseName("IX_commands_renew_principal_created");
    }
}

internal sealed class ReceiverLeaseConfiguration : IEntityTypeConfiguration<ReceiverLease>
{
    public void Configure(EntityTypeBuilder<ReceiverLease> builder)
    {
        builder.ToTable("receiver_leases");
        builder.HasKey(x => x.ConnectorId);
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.InstallationId).HasColumnName("installation_id").IsRequired();
        builder.Property(x => x.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(x => x.InstanceStartedAt).HasColumnName("instance_started_at").IsRequired();
        builder.Property(x => x.MaxSeq).HasColumnName("max_seq").IsRequired();
        builder.Property(x => x.LeaseExpiresAt).HasColumnName("lease_expires_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasOne<Connector>()
            .WithMany()
            .HasForeignKey(x => x.ConnectorId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ReceiverModelSettingsConfiguration : IEntityTypeConfiguration<ReceiverModelSettings>
{
    public void Configure(EntityTypeBuilder<ReceiverModelSettings> builder)
    {
        builder.ToTable("receiver_model_settings", table => table.HasCheckConstraint("ck_receiver_model_settings_revision", "revision >= 0"));
        builder.HasKey(item => item.ConnectorId);
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id");
        builder.Property(item => item.InstallationId).HasColumnName("installation_id").IsRequired();
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(item => item.AccessTokenId).HasColumnName("access_token_id").IsRequired();
        builder.Property(item => item.CatalogVersion).HasColumnName("catalog_version").HasMaxLength(64).IsRequired();
        builder.Property(item => item.CatalogJson).HasColumnName("catalog_json").IsRequired();
        builder.Property(item => item.Revision).HasColumnName("revision").IsRequired();
        builder.Property(item => item.DesiredJson).HasColumnName("desired_json");
        builder.Property(item => item.ReceiptJson).HasColumnName("receipt_json");
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(item => item.RouteOverridesInstanceId).HasColumnName("route_overrides_instance_id");
        builder.Property(item => item.SupportsServiceTiers).HasColumnName("supports_service_tiers");
        builder.Property(item => item.NewConversationServiceTier).HasColumnName("new_conversation_service_tier");
        builder.Property(item => item.NewConversationServiceTierRevision).HasColumnName("new_conversation_service_tier_revision");
        builder.Ignore(item => item.SupportsRouteOverrides);
        builder.HasOne<Connector>().WithOne().HasForeignKey<ReceiverModelSettings>(item => item.ConnectorId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ReceiverReportConfiguration : IEntityTypeConfiguration<ReceiverReport>
{
    public void Configure(EntityTypeBuilder<ReceiverReport> builder)
    {
        builder.ToTable("receiver_reports");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(x => x.InstallationId).HasColumnName("installation_id").IsRequired();
        builder.Property(x => x.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(x => x.InstanceStartedAt).HasColumnName("instance_started_at").IsRequired();
        builder.Property(x => x.Seq).HasColumnName("seq").IsRequired();
        builder.Property(x => x.Session).HasColumnName("session").HasMaxLength(32).IsRequired();
        builder.Property(x => x.Activity).HasColumnName("activity").HasMaxLength(32).IsRequired();
        builder.Property(x => x.StateJson).HasColumnName("state_json").IsRequired();
        builder.Property(x => x.ReportedAt).HasColumnName("reported_at").IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();
        builder.Property(x => x.StoppedAt).HasColumnName("stopped_at");
        builder.Property(x => x.RuntimeJson).HasColumnName("runtime_json");
        builder.Property(x => x.RuntimeObservedAt).HasColumnName("runtime_observed_at");
        builder.HasIndex(x => new { x.ProjectId, x.MembershipId }).IsUnique();
        builder.HasIndex(x => x.ConnectorId);
        builder.HasOne<ProjectMember>()
            .WithMany()
            .HasForeignKey(x => new { x.ProjectId, x.AgentId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MessageThoughtConfiguration : IEntityTypeConfiguration<MessageThought>
{
    public void Configure(EntityTypeBuilder<MessageThought> builder)
    {
        builder.ToTable("message_thoughts", table =>
        {
            table.HasCheckConstraint("ck_message_thoughts_truncated", "truncated IN (0, 1)");
            table.HasCheckConstraint("ck_message_thoughts_chunk_count", "chunk_count >= 0");
        });
        builder.HasKey(x => x.MessageId);
        builder.Property(x => x.MessageId).HasColumnName("message_id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.Text).HasColumnName("text").IsRequired();
        builder.Property(x => x.ChunkCount).HasColumnName("chunk_count").IsRequired();
        builder.Property(x => x.Truncated).HasColumnName("truncated").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasOne<Message>().WithOne().HasForeignKey<MessageThought>(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.AgentId);
        builder.HasIndex(x => x.ProjectId);
    }
}

internal sealed class MessageAttachmentConfiguration : IEntityTypeConfiguration<MessageAttachment>
{
    public void Configure(EntityTypeBuilder<MessageAttachment> builder)
    {
        builder.ToTable("message_attachments", table =>
        {
            table.HasCheckConstraint("ck_message_attachments_kind", "kind IN ('image', 'file')");
            table.HasCheckConstraint("ck_message_attachments_ordinal", "ordinal >= 0");
            table.HasCheckConstraint("ck_message_attachments_byte_size", "byte_size >= 0");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.MessageId).HasColumnName("message_id").IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.Ordinal).HasColumnName("ordinal").IsRequired();
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Name).HasColumnName("name").HasMaxLength(BusinessLimits.MaxAttachmentNameLength).IsRequired();
        builder.Property(x => x.MediaType).HasColumnName("media_type").HasMaxLength(100).IsRequired();
        builder.Property(x => x.ByteSize).HasColumnName("byte_size").IsRequired();
        builder.Property(x => x.Sha256).HasColumnName("sha256").HasMaxLength(64).IsRequired();
        builder.Property(x => x.StorageRef).HasColumnName("storage_ref").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Width).HasColumnName("width");
        builder.Property(x => x.Height).HasColumnName("height");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => new { x.MessageId, x.Ordinal }).IsUnique();
        builder.HasIndex(x => x.ProjectId);
    }
}

internal sealed class HubInstanceConfiguration : IEntityTypeConfiguration<HubInstance>
{
    public void Configure(EntityTypeBuilder<HubInstance> builder)
    {
        builder.ToTable("hub_instance");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(x => x.InstanceId).HasColumnName("instance_id").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
    }
}

internal sealed class ResourceClaimConfiguration : IEntityTypeConfiguration<ResourceClaim>
{
    public void Configure(EntityTypeBuilder<ResourceClaim> builder)
    {
        builder.ToTable("resource_claims");
        builder.HasKey(x => new { x.ProjectId, x.ResourceId });
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.ResourceId).HasColumnName("resource_id").HasMaxLength(128);
        builder.Property(x => x.RunId).HasColumnName("run_id").IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.HasIndex(x => x.RunId).IsUnique();
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Run>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReceiverCredentialConfiguration : IEntityTypeConfiguration<ReceiverCredential>
{
    public void Configure(EntityTypeBuilder<ReceiverCredential> builder)
    {
        builder.ToTable("receiver_credentials");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.Label).HasColumnName("label").HasMaxLength(ReceiverDiscoveryRules.MaxLabelLength).IsRequired();
        builder.Property(x => x.TokenDigest).HasColumnName("token_digest").HasMaxLength(ReceiverDiscoveryRules.MaxDigestLength).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.Ignore(x => x.IsActive);
        builder.HasIndex(x => x.TokenDigest).IsUnique();
        builder.HasIndex(x => x.TeamId);
        builder.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DiscoveredReceiverConfiguration : IEntityTypeConfiguration<DiscoveredReceiver>
{
    public void Configure(EntityTypeBuilder<DiscoveredReceiver> builder)
    {
        builder.ToTable("discovered_receivers", table =>
        {
            table.HasCheckConstraint("ck_discovered_receivers_status", "status IN ('pending', 'accepted', 'dismissed')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.CredentialId).HasColumnName("credential_id").IsRequired();
        builder.Property(x => x.InstallationId).HasColumnName("installation_id").IsRequired();
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(x => x.HarnessName).HasColumnName("harness_name").HasMaxLength(ReceiverDiscoveryRules.MaxNameLength).IsRequired();
        builder.Property(x => x.HarnessVersion).HasColumnName("harness_version").HasMaxLength(ReceiverDiscoveryRules.MaxVersionLength);
        builder.Property(x => x.ReceiverName).HasColumnName("receiver_name").HasMaxLength(ReceiverDiscoveryRules.MaxNameLength);
        builder.Property(x => x.ReceiverVersion).HasColumnName("receiver_version").HasMaxLength(ReceiverDiscoveryRules.MaxVersionLength);
        builder.Property(x => x.Host).HasColumnName("host").HasMaxLength(ReceiverDiscoveryRules.MaxHostLength);
        builder.Property(x => x.SuggestedName).HasColumnName("suggested_name").HasMaxLength(ReceiverDiscoveryRules.MaxNameLength);
        builder.Property(x => x.EntryType).HasColumnName("entry_type").HasMaxLength(ReceiverDiscoveryRules.MaxEntryTypeLength).IsRequired();
        builder.Property(x => x.Capabilities).HasColumnName("capabilities_json").IsRequired().HasJsonList();
        builder.Property(x => x.ProposedTokenDigest).HasColumnName("proposed_token_digest").HasMaxLength(ReceiverDiscoveryRules.MaxDigestLength).IsRequired();
        builder.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at").IsRequired();
        builder.Property(x => x.LastSeenAt).HasColumnName("last_seen_at").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Ignore(x => x.IsOpen);
        builder.HasIndex(x => new { x.CredentialId, x.InstallationId }).IsUnique();
        builder.HasIndex(x => new { x.TeamId, x.Status });
        builder.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ReceiverCredential>().WithMany().HasForeignKey(x => x.CredentialId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ReceiverSkillRequestConfiguration : IEntityTypeConfiguration<ReceiverSkillRequest>
{
    public void Configure(EntityTypeBuilder<ReceiverSkillRequest> builder)
    {
        builder.ToTable("receiver_skill_requests", table =>
        {
            table.HasCheckConstraint(
                "ck_receiver_skill_requests_status",
                "status IN ('pending', 'saved', 'failed', 'unsupported')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(x => x.Path).HasColumnName("path").HasMaxLength(ReceiverSkillRequest.MaxPathLength).IsRequired();
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(ReceiverSkillRequest.MaxNameLength);
        builder.Property(x => x.Description).HasColumnName("description").HasMaxLength(ReceiverSkillRequest.MaxDescriptionLength);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(x => x.Error).HasColumnName("error").HasMaxLength(ReceiverSkillRequest.MaxErrorLength);
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasIndex(x => new { x.ConnectorId, x.CreatedAt });
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Restrict);
    }
}
