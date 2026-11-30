-- Migration 053: 20261129170000_AddKeyVault

CREATE TABLE "key_vault_entries" (
    "id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "secret_version" INTEGER NOT NULL,
    "display_name" TEXT NOT NULL,
    "account_label" TEXT,
    "kind" TEXT NOT NULL,
    "owner_kind" TEXT NOT NULL,
    "owner_agent_id" TEXT,
    "created_by_principal_id" TEXT NOT NULL,
    "created_by_connector_id" TEXT,
    "created_in_project_id" TEXT,
    "created_in_branch_id" TEXT,
    "description" TEXT,
    "allowed_purposes_json" TEXT NOT NULL,
    "status" TEXT NOT NULL,
    "has_token" INTEGER NOT NULL,
    "has_api_key" INTEGER NOT NULL,
    "has_username" INTEGER NOT NULL,
    "has_password" INTEGER NOT NULL,
    "secret_hint" TEXT,
    "secret_health" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "rotated_at" TEXT,
    "revoked_at" TEXT,
    "deleted_at" TEXT,
    CONSTRAINT "PK_key_vault_entries" PRIMARY KEY ("id"),
    CONSTRAINT "ck_key_vault_entries_health" CHECK (secret_health IN ('ok', 'missing', 'unreadable')),
    CONSTRAINT "ck_key_vault_entries_kind" CHECK (kind IN ('token', 'api_key', 'username_password')),
    CONSTRAINT "ck_key_vault_entries_owner" CHECK (owner_kind IN ('user', 'agent')),
    CONSTRAINT "ck_key_vault_entries_status" CHECK (status IN ('pending_approval', 'active', 'revoked')),
    CONSTRAINT "ck_key_vault_entries_versions" CHECK (version >= 1 AND secret_version >= 1),
    CONSTRAINT "FK_key_vault_entries_agents_owner_agent_id" FOREIGN KEY ("owner_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_entries_connectors_created_by_connector_id" FOREIGN KEY ("created_by_connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_entries_projects_created_in_project_id" FOREIGN KEY ("created_in_project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE TABLE "key_vault_audit_logs" (
    "id" TEXT NOT NULL,
    "entry_id" TEXT NOT NULL,
    "entry_display_name_snapshot" TEXT NOT NULL,
    "grant_id" TEXT,
    "usage_id" TEXT,
    "action" TEXT NOT NULL,
    "actor_kind" TEXT NOT NULL,
    "actor_agent_id" TEXT,
    "actor_display_name_snapshot" TEXT,
    "target_agent_id" TEXT,
    "target_display_name_snapshot" TEXT,
    "project_id" TEXT,
    "branch_id" TEXT,
    "purpose_snapshot" TEXT,
    "fixed_summary" TEXT NOT NULL,
    "sanitized_note" TEXT,
    "status" TEXT NOT NULL,
    "occurred_at" TEXT NOT NULL,
    CONSTRAINT "PK_key_vault_audit_logs" PRIMARY KEY ("id"),
    CONSTRAINT "ck_key_vault_audit_actor_kind" CHECK (actor_kind IN ('user', 'agent', 'system')),
    CONSTRAINT "FK_key_vault_audit_logs_key_vault_entries_entry_id" FOREIGN KEY ("entry_id") REFERENCES "key_vault_entries" ("id") ON DELETE RESTRICT
);

CREATE TABLE "key_vault_grants" (
    "id" TEXT NOT NULL,
    "entry_id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "agent_id" TEXT NOT NULL,
    "scope_kind" TEXT NOT NULL,
    "project_id" TEXT,
    "branch_id" TEXT,
    "allowed_purposes_json" TEXT NOT NULL,
    "consumer_key" TEXT,
    "note" TEXT,
    "status" TEXT NOT NULL,
    "expires_at" TEXT,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "revoked_at" TEXT,
    CONSTRAINT "PK_key_vault_grants" PRIMARY KEY ("id"),
    CONSTRAINT "ck_key_vault_grants_scope" CHECK (scope_kind IN ('any_authorized_session', 'project', 'branch')),
    CONSTRAINT "ck_key_vault_grants_status" CHECK (status IN ('active', 'revoked')),
    CONSTRAINT "ck_key_vault_grants_version" CHECK (version >= 1),
    CONSTRAINT "FK_key_vault_grants_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_grants_key_vault_entries_entry_id" FOREIGN KEY ("entry_id") REFERENCES "key_vault_entries" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_grants_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE TABLE "key_vault_secrets" (
    "entry_id" TEXT NOT NULL,
    "field_key" TEXT NOT NULL,
    "secret_version" INTEGER NOT NULL,
    "ciphertext" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_key_vault_secrets" PRIMARY KEY ("entry_id", "field_key"),
    CONSTRAINT "ck_key_vault_secrets_field" CHECK (field_key IN ('token', 'api_key', 'username', 'password')),
    CONSTRAINT "ck_key_vault_secrets_version" CHECK (secret_version >= 1),
    CONSTRAINT "FK_key_vault_secrets_key_vault_entries_entry_id" FOREIGN KEY ("entry_id") REFERENCES "key_vault_entries" ("id") ON DELETE CASCADE
);

CREATE TABLE "key_vault_usage_logs" (
    "id" TEXT NOT NULL,
    "entry_id" TEXT NOT NULL,
    "entry_display_name_snapshot" TEXT NOT NULL,
    "credential_kind_snapshot" TEXT NOT NULL,
    "grant_id" TEXT,
    "secret_version" INTEGER NOT NULL,
    "consumer_key" TEXT,
    "agent_id" TEXT,
    "agent_display_name_snapshot" TEXT,
    "membership_id" TEXT,
    "connector_id" TEXT,
    "project_id" TEXT,
    "project_name_snapshot" TEXT,
    "branch_id" TEXT,
    "native_session_ref" TEXT,
    "purpose" TEXT NOT NULL,
    "sanitized_note" TEXT,
    "status" TEXT NOT NULL,
    "outcome_code" TEXT,
    "started_at" TEXT NOT NULL,
    "completed_at" TEXT,
    "expires_at" TEXT,
    "revoked_at" TEXT,
    CONSTRAINT "PK_key_vault_usage_logs" PRIMARY KEY ("id"),
    CONSTRAINT "ck_key_vault_usage_kind" CHECK (credential_kind_snapshot IN ('token', 'api_key', 'username_password')),
    CONSTRAINT "ck_key_vault_usage_secret_version" CHECK (secret_version >= 0),
    CONSTRAINT "ck_key_vault_usage_status" CHECK (status IN ('in_use', 'succeeded', 'failed', 'revoked', 'expired', 'denied')),
    CONSTRAINT "FK_key_vault_usage_logs_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_usage_logs_key_vault_entries_entry_id" FOREIGN KEY ("entry_id") REFERENCES "key_vault_entries" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_key_vault_usage_logs_key_vault_grants_grant_id" FOREIGN KEY ("grant_id") REFERENCES "key_vault_grants" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_key_vault_audit_logs_entry_id_occurred_at" ON "key_vault_audit_logs" ("entry_id", "occurred_at");

CREATE INDEX "IX_key_vault_audit_logs_occurred_at" ON "key_vault_audit_logs" ("occurred_at");

CREATE INDEX "IX_key_vault_entries_created_by_connector_id" ON "key_vault_entries" ("created_by_connector_id");

CREATE INDEX "IX_key_vault_entries_created_in_project_id" ON "key_vault_entries" ("created_in_project_id");

CREATE INDEX "IX_key_vault_entries_deleted_at_updated_at" ON "key_vault_entries" ("deleted_at", "updated_at");

CREATE INDEX "IX_key_vault_entries_owner_agent_id" ON "key_vault_entries" ("owner_agent_id");

CREATE INDEX "IX_key_vault_grants_agent_id_status" ON "key_vault_grants" ("agent_id", "status");

CREATE INDEX "IX_key_vault_grants_entry_id_agent_id" ON "key_vault_grants" ("entry_id", "agent_id");

CREATE INDEX "IX_key_vault_grants_project_id" ON "key_vault_grants" ("project_id");

CREATE INDEX "IX_key_vault_usage_logs_agent_id_started_at" ON "key_vault_usage_logs" ("agent_id", "started_at");

CREATE INDEX "IX_key_vault_usage_logs_entry_id_started_at" ON "key_vault_usage_logs" ("entry_id", "started_at");

CREATE INDEX "IX_key_vault_usage_logs_grant_id" ON "key_vault_usage_logs" ("grant_id");

CREATE INDEX "IX_key_vault_usage_logs_started_at" ON "key_vault_usage_logs" ("started_at");

CREATE INDEX "IX_key_vault_usage_logs_status_started_at" ON "key_vault_usage_logs" ("status", "started_at");
