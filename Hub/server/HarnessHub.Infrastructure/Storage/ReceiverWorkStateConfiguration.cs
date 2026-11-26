using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverWorkStateConfiguration : IEntityTypeConfiguration<ReceiverWorkState>
{
    public void Configure(EntityTypeBuilder<ReceiverWorkState> builder)
    {
        builder.ToTable("receiver_work", table =>
        {
            table.HasCheckConstraint("ck_receiver_work_generation", "generation >= 0");
            table.HasCheckConstraint("ck_receiver_work_revision", "revision >= 1");
        });
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(item => item.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(item => item.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(item => item.BranchId).HasColumnName("branch_id").IsRequired();
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id").IsRequired();
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(item => item.Generation).HasColumnName("generation").IsRequired();
        builder.Property(item => item.SessionKey).HasColumnName("session_key").HasMaxLength(128).IsRequired();
        builder.Property(item => item.Revision).HasColumnName("revision").IsRequired();
        builder.Property(item => item.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.Property(item => item.SnapshotJson).HasColumnName("snapshot_json").IsRequired();
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.BranchId }).IsUnique();
        builder.HasIndex(item => item.AgentId);
        // Removing the member removes its work panel data (receiver-work.md §5).
        builder.HasOne<ProjectMember>().WithMany().HasForeignKey(item => new { item.ProjectId, item.AgentId }).OnDelete(DeleteBehavior.Cascade);
    }
}
