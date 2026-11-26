using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class DecisionTenantSettingsConfiguration : IEntityTypeConfiguration<DecisionTenantSettings>
{
    public void Configure(EntityTypeBuilder<DecisionTenantSettings> builder)
    {
        builder.ToTable("decision_tenant_settings", table =>
        {
            table.HasCheckConstraint("ck_decision_settings_singleton", "id = 1");
            table.HasCheckConstraint("ck_decision_settings_versions", "catalog_version >= 0 AND proxy_version >= 0");
            table.HasCheckConstraint("ck_decision_settings_proxy", "proxy_mode IN ('direct','http')");
        });
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(item => item.CatalogVersion).HasColumnName("catalog_version");
        builder.Property(item => item.ActiveProviderId).HasColumnName("active_provider_id");
        builder.Property(item => item.ProxyVersion).HasColumnName("proxy_version");
        builder.Property(item => item.ProxyMode).HasColumnName("proxy_mode").HasMaxLength(12).IsRequired();
        builder.Property(item => item.ProxyAddress).HasColumnName("proxy_address").HasMaxLength(300);
        builder.HasOne<DecisionProviderRecord>().WithMany().HasForeignKey(item => item.ActiveProviderId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DecisionProviderConfiguration : IEntityTypeConfiguration<DecisionProviderRecord>
{
    public void Configure(EntityTypeBuilder<DecisionProviderRecord> builder)
    {
        builder.ToTable("decision_providers", table =>
        {
            table.HasCheckConstraint("ck_decision_provider_proxy", "proxy_mode IN ('inherit','direct')");
            table.HasCheckConstraint("ck_decision_provider_timeout", "timeout_ms BETWEEN 1000 AND 60000");
        });
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id");
        builder.Property(item => item.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
        builder.Property(item => item.TypeKey).HasColumnName("type_key").HasMaxLength(80).IsRequired();
        builder.Property(item => item.ValuesJson).HasColumnName("values_json").IsRequired();
        builder.Property(item => item.SecretsJson).HasColumnName("secrets_json").IsRequired();
        builder.Property(item => item.ProxyMode).HasColumnName("proxy_mode").HasMaxLength(12).IsRequired();
        builder.Property(item => item.TimeoutMs).HasColumnName("timeout_ms");
    }
}

internal sealed class DecisionPresetConfiguration : IEntityTypeConfiguration<DecisionPresetRecord>
{
    public void Configure(EntityTypeBuilder<DecisionPresetRecord> builder)
    {
        builder.ToTable("decision_presets", table => table.HasCheckConstraint("ck_decision_preset_version", "version >= 1"));
        builder.HasKey(item => item.Id);
        builder.Property(item => item.Id).HasColumnName("id");
        builder.Property(item => item.TeamId).HasColumnName("team_id");
        builder.Property(item => item.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
        builder.Property(item => item.NormalizedName).HasColumnName("normalized_name").HasMaxLength(100).IsRequired();
        builder.Property(item => item.Version).HasColumnName("version");
        builder.Property(item => item.RulesJson).HasColumnName("rules_json").IsRequired();
        builder.HasIndex(item => new { item.TeamId, item.NormalizedName }).IsUnique();
        builder.HasOne<Team>().WithMany().HasForeignKey(item => item.TeamId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DecisionProjectRulesConfiguration : IEntityTypeConfiguration<DecisionProjectRulesRecord>
{
    public void Configure(EntityTypeBuilder<DecisionProjectRulesRecord> builder)
    {
        builder.ToTable("decision_project_rules", table => table.HasCheckConstraint("ck_decision_project_rules_version", "version >= 1"));
        builder.HasKey(item => item.ProjectId);
        builder.Property(item => item.ProjectId).HasColumnName("project_id").ValueGeneratedNever();
        builder.Property(item => item.Version).HasColumnName("version");
        builder.Property(item => item.RulesJson).HasColumnName("rules_json").IsRequired();
        builder.HasOne<Project>().WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}
