-- Migration 020: 20261031123920_AddReceiverLifetimeCostScopes

CREATE TABLE "receiver_cost_scopes" (
    "connector_id" TEXT NOT NULL,
    "scope_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "revision" INTEGER NOT NULL,
    "estimate_json" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_cost_scopes" PRIMARY KEY ("connector_id", "scope_id"),
    CONSTRAINT "ck_receiver_cost_scopes_revision" CHECK (revision BETWEEN 1 AND 9007199254740991),
    CONSTRAINT "FK_receiver_cost_scopes_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_receiver_cost_scopes_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_receiver_cost_scopes_agent_id" ON "receiver_cost_scopes" ("agent_id");
