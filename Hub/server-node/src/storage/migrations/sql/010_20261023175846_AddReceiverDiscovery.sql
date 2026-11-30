-- Migration 010: 20261023175846_AddReceiverDiscovery

CREATE TABLE "receiver_credentials" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "label" TEXT NOT NULL,
    "token_digest" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    "last_used_at" TEXT,
    "revoked_at" TEXT,
    CONSTRAINT "PK_receiver_credentials" PRIMARY KEY ("id"),
    CONSTRAINT "FK_receiver_credentials_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE TABLE "discovered_receivers" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "credential_id" TEXT NOT NULL,
    "installation_id" TEXT NOT NULL,
    "status" TEXT NOT NULL,
    "harness_name" TEXT NOT NULL,
    "harness_version" TEXT,
    "receiver_name" TEXT,
    "receiver_version" TEXT,
    "host" TEXT,
    "suggested_name" TEXT,
    "entry_type" TEXT NOT NULL,
    "capabilities_json" TEXT NOT NULL,
    "proposed_token_digest" TEXT NOT NULL,
    "first_seen_at" TEXT NOT NULL,
    "last_seen_at" TEXT NOT NULL,
    "agent_id" TEXT,
    "connector_id" TEXT,
    CONSTRAINT "PK_discovered_receivers" PRIMARY KEY ("id"),
    CONSTRAINT "ck_discovered_receivers_status" CHECK (status IN ('pending', 'accepted', 'dismissed')),
    CONSTRAINT "FK_discovered_receivers_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_discovered_receivers_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_discovered_receivers_receiver_credentials_credential_id" FOREIGN KEY ("credential_id") REFERENCES "receiver_credentials" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_discovered_receivers_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_discovered_receivers_agent_id" ON "discovered_receivers" ("agent_id");

CREATE INDEX "IX_discovered_receivers_connector_id" ON "discovered_receivers" ("connector_id");

CREATE UNIQUE INDEX "IX_discovered_receivers_credential_id_installation_id" ON "discovered_receivers" ("credential_id", "installation_id");

CREATE INDEX "IX_discovered_receivers_team_id_status" ON "discovered_receivers" ("team_id", "status");

CREATE INDEX "IX_receiver_credentials_team_id" ON "receiver_credentials" ("team_id");

CREATE UNIQUE INDEX "IX_receiver_credentials_token_digest" ON "receiver_credentials" ("token_digest");
