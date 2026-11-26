using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class SessionTaskRecordConfiguration : IEntityTypeConfiguration<SessionTaskRecord>
{
    public void Configure(EntityTypeBuilder<SessionTaskRecord> builder)
    {
        builder.ToTable("session_tasks", table =>
            table.HasCheckConstraint("ck_session_tasks_status",
                "status IN ('active','completed','abandoned','replaced','interrupted')"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(item => item.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(item => item.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(item => item.TaskId).HasColumnName("task_id").IsRequired();
        builder.Property(item => item.SessionKey).HasColumnName("session_key").HasMaxLength(128).IsRequired();
        builder.Property(item => item.Origin).HasColumnName("origin").HasMaxLength(16).IsRequired();
        builder.Property(item => item.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(item => item.Title).HasColumnName("title").HasMaxLength(300).IsRequired();
        builder.Property(item => item.Summary).HasColumnName("summary").HasMaxLength(500);
        builder.Property(item => item.ScopeJson).HasColumnName("scope_json").IsRequired();
        builder.Property(item => item.PlanJson).HasColumnName("plan_json");
        builder.Property(item => item.StartedAt).HasColumnName("started_at").IsRequired();
        builder.Property(item => item.EndedAt).HasColumnName("ended_at");
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Ignore(item => item.IsActive);
        builder.HasIndex(item => item.TaskId).IsUnique();
        // session-tasks.md §5: at most one current task per route and branch.
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId })
            .IsUnique().HasFilter("status = 'active'").HasDatabaseName("ux_session_tasks_active");
        builder.HasIndex(item => new { item.ProjectId, item.BranchId, item.StartedAt });
        builder.HasIndex(item => item.AgentId);
        // Removing the member removes its task history; archive keeps it (same as receiver_work).
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(item => new { item.ProjectId, item.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}
