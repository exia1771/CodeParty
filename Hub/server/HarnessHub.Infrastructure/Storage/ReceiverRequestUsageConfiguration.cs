using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverRequestUsageConfiguration : IEntityTypeConfiguration<ReceiverRequestUsageState>
{
    public void Configure(EntityTypeBuilder<ReceiverRequestUsageState> builder)
    {
        builder.ToTable("receiver_request_usage");
        builder.HasKey(x => new { x.ConnectorId, x.RequestId });
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.RequestId).HasColumnName("request_id").HasMaxLength(64);
        builder.Property(x => x.EntryId).HasColumnName("entry_id").HasMaxLength(64).IsRequired();
        builder.Property(x => x.RequestKey).HasColumnName("request_key").HasMaxLength(64).IsRequired();
        builder.Property(x => x.Source).HasColumnName("source").HasMaxLength(200).IsRequired();
        builder.Property(x => x.Revision).HasColumnName("revision");
        builder.Property(x => x.EntryJson).HasColumnName("entry_json").IsRequired();
        builder.HasOne<ReceiverUsageEntryState>().WithMany()
            .HasForeignKey(x => new { x.ConnectorId, x.EntryId }).OnDelete(DeleteBehavior.Restrict);
    }
}
