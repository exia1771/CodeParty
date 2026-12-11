using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverBackgroundTaskRecordConfiguration : IEntityTypeConfiguration<ReceiverBackgroundTaskRecord>
{
    public void Configure(EntityTypeBuilder<ReceiverBackgroundTaskRecord> builder)
    {
        builder.ToTable("receiver_background_tasks", table =>
            table.HasCheckConstraint("ck_receiver_background_tasks_generation", "generation >= 0"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(item => item.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(item => item.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(item => item.SessionKey).HasColumnName("session_key").HasMaxLength(128).IsRequired();
        builder.Property(item => item.TaskId).HasColumnName("task_id").HasMaxLength(256).IsRequired();
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(item => item.Generation).HasColumnName("generation").IsRequired();
        builder.Property(item => item.Kind).HasColumnName("kind").HasMaxLength(16).IsRequired();
        builder.Property(item => item.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(item => item.StartedAt).HasColumnName("started_at").IsRequired();
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(item => item.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.Property(item => item.TaskJson).HasColumnName("task_json").IsRequired();
        builder.Property(item => item.SourceEventId).HasColumnName("source_event_id");
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId, item.SessionKey, item.TaskId }).IsUnique();
        builder.HasIndex(item => new { item.ProjectId, item.BranchId });
        builder.HasIndex(item => item.AgentId);
        // Removing the member removes its background history (receiver-background-tasks.md §4); archive keeps it.
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(item => new { item.ProjectId, item.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}
