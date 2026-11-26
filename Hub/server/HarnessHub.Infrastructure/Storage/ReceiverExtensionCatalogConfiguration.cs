using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class ReceiverExtensionCatalogConfiguration : IEntityTypeConfiguration<ReceiverExtensionCatalogState>
{
    public void Configure(EntityTypeBuilder<ReceiverExtensionCatalogState> builder)
    {
        builder.ToTable("receiver_extension_catalogs");
        builder.HasKey(item => item.ConnectorId);
        builder.Property(item => item.ConnectorId).HasColumnName("connector_id");
        builder.Property(item => item.InstallationId).HasColumnName("installation_id").IsRequired();
        builder.Property(item => item.ReceiverInstanceId).HasColumnName("receiver_instance_id").IsRequired();
        builder.Property(item => item.AccessTokenId).HasColumnName("access_token_id").IsRequired();
        builder.Property(item => item.CatalogVersion).HasColumnName("catalog_version").HasMaxLength(64).IsRequired();
        builder.Property(item => item.CatalogJson).HasColumnName("catalog_json").IsRequired();
        builder.Property(item => item.SkillRequestsSupported).HasColumnName("skill_requests_supported").IsRequired();
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasOne<Connector>().WithOne().HasForeignKey<ReceiverExtensionCatalogState>(item => item.ConnectorId).OnDelete(DeleteBehavior.Cascade);
    }
}
