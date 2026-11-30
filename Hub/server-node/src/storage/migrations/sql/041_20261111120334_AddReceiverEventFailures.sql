-- Migration 041: 20261111120334_AddReceiverEventFailures

CREATE TABLE "receiver_event_failures" (
    "failure_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "event_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "generation" INTEGER NOT NULL,
    "error_code" TEXT NOT NULL,
    "attempts" INTEGER NOT NULL,
    "failed_at" TEXT NOT NULL,
    "retry_event_id" TEXT,
    "retried_at" TEXT,
    CONSTRAINT "PK_receiver_event_failures" PRIMARY KEY ("failure_id"),
    CONSTRAINT "ck_receiver_event_failures_attempts" CHECK (attempts > 0),
    CONSTRAINT "ck_receiver_event_failures_generation" CHECK (generation >= 0),
    CONSTRAINT "FK_receiver_event_failures_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_receiver_event_failures_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_receiver_event_failures_connector_id" ON "receiver_event_failures" ("connector_id");

CREATE UNIQUE INDEX "IX_receiver_event_failures_project_id_membership_id_connector_id_event_id" ON "receiver_event_failures" ("project_id", "membership_id", "connector_id", "event_id");
