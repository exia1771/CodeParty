using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class TimelineActivityRecordConfiguration : IEntityTypeConfiguration<TimelineActivityRecord>
{
    public void Configure(EntityTypeBuilder<TimelineActivityRecord> builder)
    {
        builder.ToTable("timeline_activities");
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.ProjectId).HasColumnName("project_id");
        builder.Property(item => item.AgentId).HasColumnName("agent_id");
        builder.Property(item => item.MembershipId).HasColumnName("membership_id");
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id");
        builder.Property(item => item.SessionKey).HasColumnName("session_key").HasMaxLength(128);
        builder.Property(item => item.ActivityId).HasColumnName("activity_id").HasMaxLength(64);
        builder.Property(item => item.Kind).HasColumnName("kind").HasMaxLength(16);
        builder.Property(item => item.Subtype).HasColumnName("subtype").HasMaxLength(16);
        builder.Property(item => item.CommandPreview).HasColumnName("command_preview").HasMaxLength(160);
        builder.Property(item => item.Summary).HasColumnName("summary").HasMaxLength(64);
        builder.Property(item => item.Status).HasColumnName("status").HasMaxLength(16);
        builder.Property(item => item.StartedAt).HasColumnName("started_at");
        builder.Property(item => item.EndedAt).HasColumnName("ended_at");
        builder.Property(item => item.ObservedAt).HasColumnName("observed_at");
        builder.Property(item => item.DurationMs).HasColumnName("duration_ms");
        builder.Property(item => item.TimeSource).HasColumnName("time_source").HasMaxLength(24);
        builder.Property(item => item.SessionTaskId).HasColumnName("session_task_id");
        builder.Property(item => item.PlanEntryId).HasColumnName("plan_entry_id").HasMaxLength(64);
        builder.Property(item => item.TurnKey).HasColumnName("turn_key").HasMaxLength(64);
        builder.Property(item => item.SourceEventId).HasColumnName("source_event_id");
        builder.Property(item => item.PlanEntriesJson).HasColumnName("plan_entries_json");
        builder.Property(item => item.StepsTotal).HasColumnName("steps_total");
        builder.Property(item => item.StepsCompleted).HasColumnName("steps_completed");
        builder.Property(item => item.StepsInProgress).HasColumnName("steps_in_progress");
        builder.Property(item => item.PlanUpdatedAt).HasColumnName("plan_updated_at");
        builder.Property(item => item.FirstObservedEventSeq).HasColumnName("first_observed_event_seq");
        builder.HasIndex(item => new { item.ProjectId, item.BranchId, item.Id });
        builder.HasIndex(item => new { item.ProjectId, item.BranchId, item.SourceEventId, item.Kind });
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId, item.Id });
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId, item.ActivityId, item.Id });
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(item => new { item.ProjectId, item.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}
