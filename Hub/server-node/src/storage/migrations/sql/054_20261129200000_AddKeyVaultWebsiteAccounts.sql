-- Migration 054: 20261129200000_AddKeyVaultWebsiteAccounts

ALTER TABLE "key_vault_entries" ADD "category" TEXT NOT NULL DEFAULT 'general';

ALTER TABLE "key_vault_entries" ADD "site_domain" TEXT;

ALTER TABLE "key_vault_entries" ADD "site_origin" TEXT;

ALTER TABLE "key_vault_grants" ADD "site_origin" TEXT;

ALTER TABLE "key_vault_usage_logs" ADD "category_snapshot" TEXT NOT NULL DEFAULT 'general';

ALTER TABLE "key_vault_usage_logs" ADD "site_domain_snapshot" TEXT;

ALTER TABLE "key_vault_usage_logs" ADD "site_origin_snapshot" TEXT;

ALTER TABLE "key_vault_audit_logs" ADD "category_snapshot" TEXT NOT NULL DEFAULT 'general';

ALTER TABLE "key_vault_audit_logs" ADD "site_domain_snapshot" TEXT;

ALTER TABLE "key_vault_audit_logs" ADD "site_origin_snapshot" TEXT;

CREATE INDEX "IX_key_vault_entries_category_site_domain_deleted_at_updated_at" ON "key_vault_entries" ("category", "site_domain", "deleted_at", "updated_at");

CREATE INDEX "IX_key_vault_entries_site_origin_deleted_at" ON "key_vault_entries" ("site_origin", "deleted_at");

CREATE INDEX "IX_key_vault_usage_logs_category_snapshot_site_domain_snapshot_started_at" ON "key_vault_usage_logs" ("category_snapshot", "site_domain_snapshot", "started_at");

CREATE INDEX "IX_key_vault_audit_logs_category_snapshot_site_domain_snapshot_occurred_at" ON "key_vault_audit_logs" ("category_snapshot", "site_domain_snapshot", "occurred_at");
