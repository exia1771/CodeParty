using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverQuotaStateConfiguration : IEntityTypeConfiguration<ReceiverQuotaState>
{
    public void Configure(EntityTypeBuilder<ReceiverQuotaState> builder)
    {
        builder.ToTable("receiver_quota_states");
        builder.HasKey(x => x.ConnectorId);
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.ObservedAt).HasColumnName("observed_at").IsRequired();
        builder.Property(x => x.SnapshotJson).HasColumnName("snapshot_json").IsRequired();
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.HasIndex(x => x.AgentId);
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
    }
}
