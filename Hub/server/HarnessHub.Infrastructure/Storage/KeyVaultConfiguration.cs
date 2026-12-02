using HarnessHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace HarnessHub.Infrastructure.Storage;

internal sealed class KeyVaultEntryConfiguration : IEntityTypeConfiguration<KeyVaultEntry>
{
    public void Configure(EntityTypeBuilder<KeyVaultEntry> builder)
    {
        builder.ToTable("key_vault_entries", table =>
        {
            table.HasCheckConstraint("ck_key_vault_entries_kind", "kind IN ('token', 'api_key', 'username_password')");
            table.HasCheckConstraint("ck_key_vault_entries_owner", "owner_kind IN ('user', 'agent')");
            table.HasCheckConstraint("ck_key_vault_entries_status", "status IN ('pending_approval', 'active', 'revoked')");
            table.HasCheckConstraint("ck_key_vault_entries_health", "secret_health IN ('ok', 'missing', 'unreadable')");
            table.HasCheckConstraint("ck_key_vault_entries_versions", "version >= 1 AND secret_version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.SecretVersion).HasColumnName("secret_version").IsRequired();
        builder.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(100).IsRequired();
        builder.Property(x => x.AccountLabel).HasColumnName("account_label").HasMaxLength(120);
        builder.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
        builder.Property(x => x.Category).HasColumnName("category").HasMaxLength(32).HasDefaultValue("general").IsRequired();
        builder.Property(x => x.SiteDomain).HasColumnName("site_domain").HasMaxLength(253);
        builder.Property(x => x.SiteOrigin).HasColumnName("site_origin").HasMaxLength(270);
        builder.Property(x => x.OwnerKind).HasColumnName("owner_kind").HasMaxLength(16).IsRequired();
        builder.Property(x => x.OwnerAgentId).HasColumnName("owner_agent_id");
        builder.Property(x => x.CreatedByPrincipalId).HasColumnName("created_by_principal_id").HasMaxLength(128).IsRequired();
        builder.Property(x => x.CreatedByConnectorId).HasColumnName("created_by_connector_id");
        builder.Property(x => x.CreatedInProjectId).HasColumnName("created_in_project_id");
        builder.Property(x => x.CreatedInBranchId).HasColumnName("created_in_branch_id");
        builder.Property(x => x.Description).HasColumnName("description").HasMaxLength(1000);
        builder.Property(x => x.AllowedPurposes).HasColumnName("allowed_purposes_json").IsRequired().HasJsonList();
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
        builder.Property(x => x.HasToken).HasColumnName("has_token").IsRequired();
        builder.Property(x => x.HasApiKey).HasColumnName("has_api_key").IsRequired();
        builder.Property(x => x.HasUsername).HasColumnName("has_username").IsRequired();
        builder.Property(x => x.HasPassword).HasColumnName("has_password").IsRequired();
        builder.Property(x => x.SecretHint).HasColumnName("secret_hint").HasMaxLength(64);
        builder.Property(x => x.UsernameHint).HasColumnName("username_hint").HasMaxLength(64);
        builder.Property(x => x.SecretHealth).HasColumnName("secret_health").HasMaxLength(16).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(x => x.RotatedAt).HasColumnName("rotated_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.Property(x => x.DeletedAt).HasColumnName("deleted_at");

        builder.HasIndex(x => x.OwnerAgentId);
        builder.HasIndex(x => new { x.DeletedAt, x.UpdatedAt });
        builder.HasIndex(x => new { x.Category, x.SiteDomain, x.DeletedAt, x.UpdatedAt });
        builder.HasIndex(x => new { x.SiteOrigin, x.DeletedAt });
        builder.HasIndex(x => x.CreatedByConnectorId);
        builder.HasIndex(x => x.CreatedInProjectId);

        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.OwnerAgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Connector>().WithMany().HasForeignKey(x => x.CreatedByConnectorId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.CreatedInProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class KeyVaultSecretFieldConfiguration : IEntityTypeConfiguration<KeyVaultSecretField>
{
    public void Configure(EntityTypeBuilder<KeyVaultSecretField> builder)
    {
        builder.ToTable("key_vault_secrets", table =>
        {
            table.HasCheckConstraint("ck_key_vault_secrets_field", "field_key IN ('token', 'api_key', 'username', 'password')");
            table.HasCheckConstraint("ck_key_vault_secrets_version", "secret_version >= 1");
        });
        builder.HasKey(x => new { x.EntryId, x.FieldKey });
        builder.Property(x => x.EntryId).HasColumnName("entry_id");
        builder.Property(x => x.FieldKey).HasColumnName("field_key").HasMaxLength(32);
        builder.Property(x => x.SecretVersion).HasColumnName("secret_version").IsRequired();
        builder.Property(x => x.Ciphertext).HasColumnName("ciphertext").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.HasOne<KeyVaultEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class KeyVaultGrantConfiguration : IEntityTypeConfiguration<KeyVaultGrant>
{
    public void Configure(EntityTypeBuilder<KeyVaultGrant> builder)
    {
        builder.ToTable("key_vault_grants", table =>
        {
            table.HasCheckConstraint("ck_key_vault_grants_scope", "scope_kind IN ('any_authorized_session', 'project', 'branch')");
            table.HasCheckConstraint("ck_key_vault_grants_status", "status IN ('active', 'revoked')");
            table.HasCheckConstraint("ck_key_vault_grants_version", "version >= 1");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.EntryId).HasColumnName("entry_id").IsRequired();
        builder.Property(x => x.Version).HasColumnName("version").IsRequired();
        builder.Property(x => x.AgentId).HasColumnName("agent_id").IsRequired();
        builder.Property(x => x.ScopeKind).HasColumnName("scope_kind").HasMaxLength(32).IsRequired();
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.AllowedPurposes).HasColumnName("allowed_purposes_json").IsRequired().HasJsonList();
        builder.Property(x => x.ConsumerKey).HasColumnName("consumer_key").HasMaxLength(80);
        builder.Property(x => x.SiteOrigin).HasColumnName("site_origin").HasMaxLength(270);
        builder.Property(x => x.DeviceBindingsJson).HasColumnName("device_bindings_json");
        builder.Property(x => x.Note).HasColumnName("note").HasMaxLength(240);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(16).IsRequired();
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");

        builder.HasIndex(x => new { x.EntryId, x.AgentId });
        builder.HasIndex(x => new { x.AgentId, x.Status });
        builder.HasIndex(x => x.ProjectId);

        builder.HasOne<KeyVaultEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class KeyVaultUsageLogConfiguration : IEntityTypeConfiguration<KeyVaultUsageLog>
{
    public void Configure(EntityTypeBuilder<KeyVaultUsageLog> builder)
    {
        builder.ToTable("key_vault_usage_logs", table =>
        {
            table.HasCheckConstraint("ck_key_vault_usage_status", "status IN ('in_use', 'succeeded', 'failed', 'revoked', 'expired', 'denied')");
            table.HasCheckConstraint("ck_key_vault_usage_kind", "credential_kind_snapshot IN ('token', 'api_key', 'username_password')");
            table.HasCheckConstraint("ck_key_vault_usage_secret_version", "secret_version >= 0");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.EntryId).HasColumnName("entry_id").IsRequired();
        builder.Property(x => x.EntryDisplayNameSnapshot).HasColumnName("entry_display_name_snapshot").HasMaxLength(100).IsRequired();
        builder.Property(x => x.CredentialKindSnapshot).HasColumnName("credential_kind_snapshot").HasMaxLength(32).IsRequired();
        builder.Property(x => x.CategorySnapshot).HasColumnName("category_snapshot").HasMaxLength(32).HasDefaultValue("general").IsRequired();
        builder.Property(x => x.SiteDomainSnapshot).HasColumnName("site_domain_snapshot").HasMaxLength(253);
        builder.Property(x => x.SiteOriginSnapshot).HasColumnName("site_origin_snapshot").HasMaxLength(270);
        builder.Property(x => x.GrantId).HasColumnName("grant_id");
        builder.Property(x => x.SecretVersion).HasColumnName("secret_version").IsRequired();
        builder.Property(x => x.ConsumerKey).HasColumnName("consumer_key").HasMaxLength(80);
        builder.Property(x => x.AgentId).HasColumnName("agent_id");
        builder.Property(x => x.AgentDisplayNameSnapshot).HasColumnName("agent_display_name_snapshot").HasMaxLength(80);
        builder.Property(x => x.MembershipId).HasColumnName("membership_id");
        builder.Property(x => x.ConnectorId).HasColumnName("connector_id");
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.ProjectNameSnapshot).HasColumnName("project_name_snapshot").HasMaxLength(80);
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.NativeSessionRef).HasColumnName("native_session_ref").HasMaxLength(120);
        builder.Property(x => x.Purpose).HasColumnName("purpose").HasMaxLength(80).IsRequired();
        builder.Property(x => x.SanitizedNote).HasColumnName("sanitized_note").HasMaxLength(240);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(24).IsRequired();
        builder.Property(x => x.OutcomeCode).HasColumnName("outcome_code").HasMaxLength(64);
        builder.Property(x => x.StartedAt).HasColumnName("started_at").IsRequired();
        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");
        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at");
        builder.Property(x => x.RevokedAt).HasColumnName("revoked_at");
        builder.Property(x => x.DeviceConnectorId).HasColumnName("device_connector_id");
        builder.Property(x => x.DeviceInstallationId).HasColumnName("device_installation_id");
        builder.Property(x => x.DeviceDisplayName).HasColumnName("device_display_name").HasMaxLength(100);

        builder.HasIndex(x => new { x.Status, x.StartedAt });
        builder.HasIndex(x => new { x.EntryId, x.StartedAt });
        builder.HasIndex(x => new { x.AgentId, x.StartedAt });
        builder.HasIndex(x => new { x.CategorySnapshot, x.SiteDomainSnapshot, x.StartedAt });
        builder.HasIndex(x => x.GrantId);
        builder.HasIndex(x => x.StartedAt);

        builder.HasOne<KeyVaultEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<KeyVaultGrant>().WithMany().HasForeignKey(x => x.GrantId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Agent>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class KeyVaultAuditLogConfiguration : IEntityTypeConfiguration<KeyVaultAuditLog>
{
    public void Configure(EntityTypeBuilder<KeyVaultAuditLog> builder)
    {
        builder.ToTable("key_vault_audit_logs", table =>
        {
            table.HasCheckConstraint("ck_key_vault_audit_actor_kind", "actor_kind IN ('user', 'agent', 'system')");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("id");
        builder.Property(x => x.EntryId).HasColumnName("entry_id").IsRequired();
        builder.Property(x => x.EntryDisplayNameSnapshot).HasColumnName("entry_display_name_snapshot").HasMaxLength(100).IsRequired();
        builder.Property(x => x.CategorySnapshot).HasColumnName("category_snapshot").HasMaxLength(32).HasDefaultValue("general").IsRequired();
        builder.Property(x => x.SiteDomainSnapshot).HasColumnName("site_domain_snapshot").HasMaxLength(253);
        builder.Property(x => x.SiteOriginSnapshot).HasColumnName("site_origin_snapshot").HasMaxLength(270);
        builder.Property(x => x.GrantId).HasColumnName("grant_id");
        builder.Property(x => x.UsageId).HasColumnName("usage_id");
        builder.Property(x => x.Action).HasColumnName("action").HasMaxLength(32).IsRequired();
        builder.Property(x => x.ActorKind).HasColumnName("actor_kind").HasMaxLength(16).IsRequired();
        builder.Property(x => x.ActorAgentId).HasColumnName("actor_agent_id");
        builder.Property(x => x.ActorDisplayNameSnapshot).HasColumnName("actor_display_name_snapshot").HasMaxLength(80);
        builder.Property(x => x.TargetAgentId).HasColumnName("target_agent_id");
        builder.Property(x => x.TargetDisplayNameSnapshot).HasColumnName("target_display_name_snapshot").HasMaxLength(80);
        builder.Property(x => x.ProjectId).HasColumnName("project_id");
        builder.Property(x => x.BranchId).HasColumnName("branch_id");
        builder.Property(x => x.PurposeSnapshot).HasColumnName("purpose_snapshot").HasMaxLength(80);
        builder.Property(x => x.FixedSummary).HasColumnName("fixed_summary").HasMaxLength(300).IsRequired();
        builder.Property(x => x.SanitizedNote).HasColumnName("sanitized_note").HasMaxLength(240);
        builder.Property(x => x.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
        builder.Property(x => x.OccurredAt).HasColumnName("occurred_at").IsRequired();
        builder.Property(x => x.DeviceConnectorId).HasColumnName("device_connector_id");
        builder.Property(x => x.DeviceInstallationId).HasColumnName("device_installation_id");
        builder.Property(x => x.DeviceDisplayName).HasColumnName("device_display_name").HasMaxLength(100);

        builder.HasIndex(x => new { x.EntryId, x.OccurredAt });
        builder.HasIndex(x => new { x.CategorySnapshot, x.SiteDomainSnapshot, x.OccurredAt });
        builder.HasIndex(x => x.OccurredAt);

        builder.HasOne<KeyVaultEntry>().WithMany().HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Restrict);
    }
}
