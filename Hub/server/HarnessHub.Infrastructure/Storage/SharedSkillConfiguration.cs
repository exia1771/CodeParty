using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class SharedSkillConfiguration : IEntityTypeConfiguration<SharedSkill>
{
    public void Configure(EntityTypeBuilder<SharedSkill> builder)
    {
        builder.ToTable("shared_skills", table =>
        {
            table.HasCheckConstraint("ck_shared_skills_version", "version >= 1");
            table.HasCheckConstraint("ck_shared_skills_file_count", "file_count >= 1");
            table.HasCheckConstraint("ck_shared_skills_total_bytes", "total_bytes >= 0");
        });
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id");
        builder.Property(item => item.TeamId).HasColumnName("team_id").IsRequired();
        builder.Property(item => item.Version).HasColumnName("version").IsRequired();
        builder.Property(item => item.Enabled).HasColumnName("enabled").IsRequired().HasDefaultValue(true);
        builder.Property(item => item.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
        builder.Property(item => item.Description).HasColumnName("description").HasMaxLength(1000);
        builder.Property(item => item.DefinitionVersion).HasColumnName("definition_version").HasMaxLength(64).IsRequired();
        builder.Property(item => item.FileCount).HasColumnName("file_count").IsRequired();
        builder.Property(item => item.TotalBytes).HasColumnName("total_bytes").IsRequired();
        builder.Property(item => item.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(item => item.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(item => item.DeletedAt).HasColumnName("deleted_at");
        builder.HasIndex(item => item.TeamId);
        builder.HasOne<Team>().WithMany().HasForeignKey(item => item.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SharedSkillFileConfiguration : IEntityTypeConfiguration<SharedSkillFile>
{
    public void Configure(EntityTypeBuilder<SharedSkillFile> builder)
    {
        builder.ToTable("shared_skill_files", table =>
        {
            table.HasCheckConstraint("ck_shared_skill_files_byte_size", "byte_size >= 0");
        });
        builder.HasKey(item => new { item.SkillId, item.Path });
        builder.Property(item => item.SkillId).HasColumnName("skill_id").IsRequired();
        builder.Property(item => item.Path).HasColumnName("path").HasMaxLength(512).IsRequired();
        builder.Property(item => item.ContentBase64).HasColumnName("content_base64").IsRequired();
        builder.Property(item => item.ByteSize).HasColumnName("byte_size").IsRequired();
        builder.Property(item => item.Sha256).HasColumnName("sha256").HasMaxLength(64).IsRequired();
        builder.HasOne<SharedSkill>().WithMany().HasForeignKey(item => item.SkillId).OnDelete(DeleteBehavior.Cascade);
    }
}
