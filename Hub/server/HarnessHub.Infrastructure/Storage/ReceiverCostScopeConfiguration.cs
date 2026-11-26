using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverCostScopeConfiguration : IEntityTypeConfiguration<ReceiverCostScopeState>
{
    public void Configure(EntityTypeBuilder<ReceiverCostScopeState> builder)
    {
        builder.ToTable("receiver_cost_scopes", table => table.HasCheckConstraint("ck_receiver_cost_scopes_revision", "revision BETWEEN 1 AND 9007199254740991"));
        builder.HasKey(x => new { x.ConnectorId, x.ScopeId });
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.ScopeId).HasColumnName("scope_id").HasMaxLength(64);
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.Revision).HasColumnName("revision").IsRequired();
        builder.Property(x => x.EstimateJson).HasColumnName("estimate_json").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasIndex(x => x.AgentId);
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
    }
}
