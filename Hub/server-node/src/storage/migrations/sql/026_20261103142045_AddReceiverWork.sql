-- Migration 026: 20261103142045_AddReceiverWork

CREATE TABLE "receiver_work" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_receiver_work" PRIMARY KEY AUTOINCREMENT,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "generation" INTEGER NOT NULL,
    "session_key" TEXT NOT NULL,
    "revision" INTEGER NOT NULL,
    "received_at" TEXT NOT NULL,
    "snapshot_json" TEXT NOT NULL,
    CONSTRAINT "ck_receiver_work_generation" CHECK (generation >= 0),
    CONSTRAINT "ck_receiver_work_revision" CHECK (revision >= 1),
    CONSTRAINT "FK_receiver_work_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE INDEX "IX_receiver_work_agent_id" ON "receiver_work" ("agent_id");

CREATE INDEX "IX_receiver_work_project_id_agent_id" ON "receiver_work" ("project_id", "agent_id");

CREATE UNIQUE INDEX "IX_receiver_work_project_id_membership_id" ON "receiver_work" ("project_id", "membership_id");
