using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverUsageEntryConfiguration : IEntityTypeConfiguration<ReceiverUsageEntryState>
{
    public void Configure(EntityTypeBuilder<ReceiverUsageEntryState> builder)
    {
        builder.ToTable("receiver_usage_entries");
        builder.HasKey(x => new { x.ConnectorId, x.EntryId });
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.EntryId).HasColumnName("entry_id").HasMaxLength(64);
        builder.Property(x => x.SessionKey).HasColumnName("session_key").HasMaxLength(64).IsRequired();
        builder.Property(x => x.TurnKey).HasColumnName("turn_key").HasMaxLength(64).IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id").IsRequired();
        builder.Property(x => x.MembershipId).HasColumnName("membership_id").IsRequired();
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.ProjectKind).HasColumnName("project_kind").HasMaxLength(16).IsRequired();
        builder.Property(x => x.SourceEventId).HasColumnName("source_event_id");
        builder.Property(x => x.TurnSnapshotJson).HasColumnName("turn_snapshot_json");
        builder.Property(x => x.ActivitySourceConfirmed).HasColumnName("activity_source_confirmed");
        builder.HasIndex(x => new { x.ProjectId, x.BranchId, x.MembershipId, x.SourceEventId });
        builder.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        builder.Property(x => x.ObservedAt).HasColumnName("observed_at").IsRequired();
        builder.Property(x => x.ReceivedAt).HasColumnName("received_at").IsRequired();
        builder.Property(x => x.ModelProvider).HasColumnName("model_provider").HasMaxLength(200);
        builder.Property(x => x.ModelId).HasColumnName("model_id").HasMaxLength(512);
        builder.Property(x => x.UsageJson).HasColumnName("usage_json").IsRequired();
        builder.Property(x => x.CostJson).HasColumnName("cost_json");
        builder.Property(x => x.TurnDurationMs).HasColumnName("turn_duration_ms");
        builder.Property(x => x.OutputThroughputJson).HasColumnName("output_throughput_json");
        builder.Property(x => x.Attribution).HasColumnName("attribution").HasMaxLength(32).IsRequired();
        builder.Property(x => x.CoveredByRun).HasColumnName("covered_by_run").IsRequired();

        builder.HasIndex(x => new { x.TeamId, x.AgentId, x.OccurredAt });
        builder.HasIndex(x => new { x.ConnectorId, x.SessionKey, x.TurnKey }).IsUnique();
        builder.HasIndex(x => new { x.ProjectId, x.MembershipId });
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.ConnectorId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
    }
}
