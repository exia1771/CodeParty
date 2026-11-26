using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverEndpointConfiguration : IEntityTypeConfiguration<ReceiverEndpoint>
{
    public void Configure(EntityTypeBuilder<ReceiverEndpoint> builder)
    {
        builder.ToTable("receiver_endpoints");
        builder.HasKey(x => x.ConnectorId);
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.InstallationId).HasColumnName("installation_id");
        builder.Property(x => x.ReceiverInstanceId).HasColumnName("receiver_instance_id");
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120);
        builder.Property(x => x.DefaultWorkspace).HasColumnName("default_workspace").HasMaxLength(500);
        builder.Property(x => x.PathKind).HasColumnName("path_kind").HasMaxLength(8);
        builder.Property(x => x.DeviceFingerprint).HasColumnName("device_fingerprint").HasMaxLength(64);
        builder.Property(x => x.BrowseRoots).HasColumnName("browse_roots_json").HasJsonList().IsRequired();
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ReceiverRuntimeSnapshotConfiguration : IEntityTypeConfiguration<ReceiverRuntimeSnapshot>
{
    public void Configure(EntityTypeBuilder<ReceiverRuntimeSnapshot> builder)
    {
        builder.ToTable("receiver_runtime_snapshots");
        builder.HasKey(x => new { x.ProjectId, x.MembershipId, x.BranchId, x.ConnectorId, x.Generation, x.SessionKey });
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.MembershipId).HasColumnName("membership_id");
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.Generation).HasColumnName("generation");
        builder.Property(x => x.SessionKey).HasColumnName("session_key").HasMaxLength(40);
        builder.Property(x => x.ObservedAt).HasColumnName("observed_at").IsRequired();
        builder.Property(x => x.RuntimeJson).HasColumnName("runtime_json").IsRequired();
        builder.HasIndex(x => new { x.ProjectId, x.SessionKey });
    }
}
