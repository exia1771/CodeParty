-- Migration 022: 20261101054208_AddReceiverTurnStops

CREATE TABLE "receiver_turn_stops" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_receiver_turn_stops" PRIMARY KEY AUTOINCREMENT,
    "request_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "generation" INTEGER NOT NULL,
    "execution_id" TEXT NOT NULL,
    "action_id" TEXT NOT NULL,
    "state" TEXT NOT NULL,
    "requested_at" TEXT NOT NULL,
    "completed_at" TEXT,
    "error_code" TEXT,
    CONSTRAINT "ck_receiver_turn_stops_generation" CHECK (generation >= 0),
    CONSTRAINT "ck_receiver_turn_stops_state" CHECK (state IN ('requested', 'interrupted', 'already_finished', 'failed')),
    CONSTRAINT "FK_receiver_turn_stops_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_receiver_turn_stops_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_receiver_turn_stops_connector_id" ON "receiver_turn_stops" ("connector_id");

CREATE INDEX "IX_receiver_turn_stops_project_id_membership_id_connector_id_generation_action_id" ON "receiver_turn_stops" ("project_id", "membership_id", "connector_id", "generation", "action_id");

CREATE UNIQUE INDEX "IX_receiver_turn_stops_request_id" ON "receiver_turn_stops" ("request_id");
