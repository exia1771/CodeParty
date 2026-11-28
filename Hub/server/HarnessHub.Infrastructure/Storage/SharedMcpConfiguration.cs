using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class SharedMcpConfiguration : IEntityTypeConfiguration<SharedMcp>
{
    public void Configure(EntityTypeBuilder<SharedMcp> builder)
    {
        builder.ToTable("shared_mcps", table => table.HasCheckConstraint("ck_shared_mcps_version", "version >= 1"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id");
        builder.Property(item => item.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(item => item.Version).HasColumnName("version").IsRequired();
        builder.Property(item => item.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
        builder.Property(item => item.Description).HasColumnName("description").HasMaxLength(1000);
        builder.Property(item => item.Enabled).HasColumnName("enabled").IsRequired().HasDefaultValue(true);
        builder.Property(item => item.ConfigurationJson).HasColumnName("configuration_json").IsRequired();
        builder.Property(item => item.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(item => item.DeletedAt).HasColumnName("deleted_at");
        builder.HasIndex(item => item.TeamId);
        builder.HasOne<Team>().WithMany().HasForeignKey(item => item.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}
