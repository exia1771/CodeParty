using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverEventFailureConfiguration : IEntityTypeConfiguration<ReceiverEventFailure>
{
    public void Configure(EntityTypeBuilder<ReceiverEventFailure> builder)
    {
        builder.ToTable("receiver_event_failures", table =>
        {
            table.HasCheckConstraint("ck_receiver_event_failures_generation", "generation >= 0");
            table.HasCheckConstraint("ck_receiver_event_failures_attempts", "attempts > 0");
        });
        builder.HasKey(item => item.FailureId);
        builder.Property(item => item.FailureId).HasColumnName("failure_id");
        builder.Property(item => item.ProjectId).HasColumnName("project_id");
        builder.Property(item => item.MembershipId).HasColumnName("membership_id");
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id");
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id");
        builder.Property(item => item.EventId).HasColumnName("event_id");
        builder.Property(item => item.BranchId).HasColumnName("branch_id");
        builder.Property(item => item.Generation).HasColumnName("generation");
        builder.Property(item => item.ErrorCode).HasColumnName("error_code").HasMaxLength(40).IsRequired();
        builder.Property(item => item.Attempts).HasColumnName("attempts");
        builder.Property(item => item.FailedAt).HasColumnName("failed_at");
        builder.Property(item => item.RetryEventId).HasColumnName("retry_event_id");
        builder.Property(item => item.RetriedAt).HasColumnName("retried_at");
        builder.HasIndex(item => new { item.ProjectId, item.MembershipId, item.ConnectorId, item.EventId }).IsUnique();
        builder.HasOne<Project>().WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Connector>().WithMany().HasForeignKey(item => item.ConnectorId).OnDelete(DeleteBehavior.Restrict);
    }
}
