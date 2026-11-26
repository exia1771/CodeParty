using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverTurnStopConfiguration : IEntityTypeConfiguration<ReceiverTurnStop>
{
    public void Configure(EntityTypeBuilder<ReceiverTurnStop> builder)
    {
        builder.ToTable("receiver_turn_stops", table =>
        {
            table.HasCheckConstraint("ck_receiver_turn_stops_generation", "generation >= 0");
            table.HasCheckConstraint("ck_receiver_turn_stops_state", "state IN ('requested', 'interrupted', 'already_finished', 'failed')");
        });
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedOnAdd();
        builder.Property(item => item.RequestId).HasColumnName("request_id");
        builder.Property(item => item.ProjectId).HasColumnName("project_id");
        builder.Property(item => item.MembershipId).HasColumnName("membership_id");
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id");
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id");
        builder.Property(item => item.Generation).HasColumnName("generation");
        builder.Property(item => item.ExecutionId).HasColumnName("execution_id");
        builder.Property(item => item.ActionId).HasColumnName("action_id").HasMaxLength(33).IsRequired();
        builder.Property(item => item.State).HasColumnName("state").HasMaxLength(24).IsRequired();
        builder.Property(item => item.RequestedAt).HasColumnName("requested_at");
        builder.Property(item => item.CompletedAt).HasColumnName("completed_at");
        builder.Property(item => item.ErrorCode).HasColumnName("error_code").HasMaxLength(40);
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.HasIndex(item => item.RequestId).IsUnique();
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.ConnectorId, item.Generation, item.ActionId });
        builder.HasOne<Project>().WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Connector>().WithMany().HasForeignKey(item => item.ConnectorId).OnDelete(DeleteBehavior.Restrict);
    }
}
