-- Migration 050: 20261122081930_AddReceiverGroupWorkflows

ALTER TABLE "projects" ADD "receivers_locked" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "initial_receiver_workspace" TEXT;

ALTER TABLE "messages" ADD "author_connector_name" TEXT;

CREATE TABLE "receiver_endpoints" (
    "connector_id" TEXT NOT NULL,
    "installation_id" TEXT,
    "receiver_instance_id" TEXT,
    "display_name" TEXT,
    "default_workspace" TEXT,
    "path_kind" TEXT,
    "device_fingerprint" TEXT,
    "browse_roots_json" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_endpoints" PRIMARY KEY ("connector_id"),
    CONSTRAINT "FK_receiver_endpoints_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);

CREATE TABLE "receiver_runtime_snapshots" (
    "project_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "generation" INTEGER NOT NULL,
    "session_key" TEXT NOT NULL,
    "observed_at" TEXT NOT NULL,
    "runtime_json" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_runtime_snapshots" PRIMARY KEY ("project_id", "membership_id", "branch_id", "connector_id", "generation", "session_key")
);

CREATE INDEX "IX_receiver_runtime_snapshots_project_id_session_key" ON "receiver_runtime_snapshots" ("project_id", "session_key");
