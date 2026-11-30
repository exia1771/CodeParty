-- Migration 007: 20261022171330_AddReceiverReports

ALTER TABLE "commands" ADD "entity_id" TEXT;

ALTER TABLE "commands" ADD "entity_kind" TEXT;

ALTER TABLE "commands" ADD "project_id" TEXT;

CREATE TABLE "hub_instance" (
    "id" INTEGER NOT NULL,
    "instance_id" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_hub_instance" PRIMARY KEY ("id")
);

CREATE TABLE "receiver_leases" (
    "connector_id" TEXT NOT NULL,
    "installation_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "instance_started_at" TEXT NOT NULL,
    "max_seq" INTEGER NOT NULL,
    "lease_expires_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_leases" PRIMARY KEY ("connector_id"),
    CONSTRAINT "FK_receiver_leases_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);

CREATE TABLE "receiver_reports" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "installation_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "instance_started_at" TEXT NOT NULL,
    "seq" INTEGER NOT NULL,
    "session" TEXT NOT NULL,
    "activity" TEXT NOT NULL,
    "state_json" TEXT NOT NULL,
    "reported_at" TEXT NOT NULL,
    "expires_at" TEXT NOT NULL,
    "stopped_at" TEXT,
    CONSTRAINT "PK_receiver_reports" PRIMARY KEY ("id"),
    CONSTRAINT "FK_receiver_reports_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE INDEX "IX_receiver_reports_connector_id" ON "receiver_reports" ("connector_id");

CREATE INDEX "IX_receiver_reports_project_id_agent_id" ON "receiver_reports" ("project_id", "agent_id");

CREATE UNIQUE INDEX "IX_receiver_reports_project_id_membership_id" ON "receiver_reports" ("project_id", "membership_id");
