-- Migration 036: 20261107080611_AddReceiverQuotas

CREATE TABLE "receiver_quota_states" (
    "connector_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "observed_at" TEXT NOT NULL,
    "snapshot_json" TEXT NOT NULL,
    "received_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_quota_states" PRIMARY KEY ("connector_id"),
    CONSTRAINT "FK_receiver_quota_states_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_receiver_quota_states_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);

CREATE INDEX "IX_receiver_quota_states_agent_id" ON "receiver_quota_states" ("agent_id");
