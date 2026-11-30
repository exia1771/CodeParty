-- Migration 043: 20261120145528_AddReceiverUsageLedger

CREATE TABLE "receiver_usage_entries" (
    "connector_id" TEXT NOT NULL,
    "entry_id" TEXT NOT NULL,
    "session_key" TEXT NOT NULL,
    "turn_key" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT,
    "project_kind" TEXT NOT NULL,
    "source_event_id" TEXT,
    "occurred_at" TEXT,
    "observed_at" TEXT NOT NULL,
    "received_at" TEXT NOT NULL,
    "model_provider" TEXT,
    "model_id" TEXT,
    "usage_json" TEXT NOT NULL,
    "cost_json" TEXT,
    "attribution" TEXT NOT NULL,
    "covered_by_run" INTEGER NOT NULL,
    CONSTRAINT "PK_receiver_usage_entries" PRIMARY KEY ("connector_id", "entry_id"),
    CONSTRAINT "FK_receiver_usage_entries_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_receiver_usage_entries_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_receiver_usage_entries_agent_id" ON "receiver_usage_entries" ("agent_id");

CREATE INDEX "IX_receiver_usage_entries_project_id_membership_id" ON "receiver_usage_entries" ("project_id", "membership_id");

CREATE INDEX "IX_receiver_usage_entries_team_id_agent_id_occurred_at" ON "receiver_usage_entries" ("team_id", "agent_id", "occurred_at");
