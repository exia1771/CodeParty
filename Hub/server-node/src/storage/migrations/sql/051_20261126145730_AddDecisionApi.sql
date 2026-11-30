-- Migration 051: 20261126145730_AddDecisionApi

CREATE TABLE "decision_presets" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "normalized_name" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "rules_json" TEXT NOT NULL,
    CONSTRAINT "PK_decision_presets" PRIMARY KEY ("id"),
    CONSTRAINT "ck_decision_preset_version" CHECK (version >= 1),
    CONSTRAINT "FK_decision_presets_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE TABLE "decision_project_rules" (
    "project_id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "rules_json" TEXT NOT NULL,
    CONSTRAINT "PK_decision_project_rules" PRIMARY KEY ("project_id"),
    CONSTRAINT "ck_decision_project_rules_version" CHECK (version >= 1),
    CONSTRAINT "FK_decision_project_rules_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE TABLE "decision_providers" (
    "id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "type_key" TEXT NOT NULL,
    "values_json" TEXT NOT NULL,
    "secrets_json" TEXT NOT NULL,
    "proxy_mode" TEXT NOT NULL,
    "timeout_ms" INTEGER NOT NULL,
    CONSTRAINT "PK_decision_providers" PRIMARY KEY ("id"),
    CONSTRAINT "ck_decision_provider_proxy" CHECK (proxy_mode IN ('inherit','direct')),
    CONSTRAINT "ck_decision_provider_timeout" CHECK (timeout_ms BETWEEN 1000 AND 60000)
);

CREATE TABLE "decision_tenant_settings" (
    "id" INTEGER NOT NULL,
    "catalog_version" INTEGER NOT NULL,
    "active_provider_id" TEXT,
    "proxy_version" INTEGER NOT NULL,
    "proxy_mode" TEXT NOT NULL,
    "proxy_address" TEXT,
    CONSTRAINT "PK_decision_tenant_settings" PRIMARY KEY ("id"),
    CONSTRAINT "ck_decision_settings_proxy" CHECK (proxy_mode IN ('direct','http')),
    CONSTRAINT "ck_decision_settings_singleton" CHECK (id = 1),
    CONSTRAINT "ck_decision_settings_versions" CHECK (catalog_version >= 0 AND proxy_version >= 0),
    CONSTRAINT "FK_decision_tenant_settings_decision_providers_active_provider_id" FOREIGN KEY ("active_provider_id") REFERENCES "decision_providers" ("id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_decision_presets_team_id_normalized_name" ON "decision_presets" ("team_id", "normalized_name");

CREATE INDEX "IX_decision_tenant_settings_active_provider_id" ON "decision_tenant_settings" ("active_provider_id");
