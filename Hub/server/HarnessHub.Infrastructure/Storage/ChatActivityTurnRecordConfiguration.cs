using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ChatActivityTurnRecordConfiguration : IEntityTypeConfiguration<ChatActivityTurnRecord>
{
    public void Configure(EntityTypeBuilder<ChatActivityTurnRecord> builder)
    {
        builder.ToTable("chat_activity_turns");
        builder.HasKey(row => row.Id);
        builder.Property(row => row.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(row => row.ProjectId).HasColumnName("project_id");
        builder.Property(row => row.BranchId).HasColumnName("branch_id");
        builder.Property(row => row.MembershipId).HasColumnName("membership_id");
        builder.Property(row => row.AgentId).HasColumnName("agent_id");
        builder.Property(row => row.ConnectorId).HasColumnName("connector_id");
        builder.Property(row => row.SourceEventId).HasColumnName("source_event_id");
        builder.Property(row => row.FirstStartedAt).HasColumnName("first_started_at");
        builder.Property(row => row.LastExecutionId).HasColumnName("last_execution_id");
        builder.Property(row => row.LastExecutionStartedAt).HasColumnName("last_execution_started_at");
        builder.Property(row => row.NativeProgressAt).HasColumnName("native_progress_at");
        builder.Property(row => row.LastOutcome).HasColumnName("last_outcome").HasMaxLength(32);
        builder.Property(row => row.LastOutcomeAt).HasColumnName("last_outcome_at");
        builder.Property(row => row.ObservedAt).HasColumnName("observed_at");
        builder.Property(row => row.ContextJson).HasColumnName("context_json");
        builder.Property(row => row.ContextObservedAt).HasColumnName("context_observed_at");
        builder.Property(row => row.DisplayAnchorMessageId).HasColumnName("display_anchor_message_id");
        builder.Property(row => row.DisplayAnchorReceivedAt).HasColumnName("display_anchor_received_at");
        builder.Property(row => row.PreviousDisplayAnchorsJson).HasColumnName("previous_display_anchors_json");
        builder.HasIndex(row => new { row.ProjectId, row.BranchId, row.Id });
        builder.HasIndex(row => new { row.ProjectId, row.BranchId, row.MembershipId, row.SourceEventId }).IsUnique();
        builder.HasIndex(row => new { row.ProjectId, row.BranchId, row.MembershipId, row.Id });
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(row => new { row.ProjectId, row.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}
