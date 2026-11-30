-- Migration 030: 20261104164719_AddReceiverBackgroundTasks

CREATE TABLE "receiver_background_tasks" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_receiver_background_tasks" PRIMARY KEY AUTOINCREMENT,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "session_key" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "generation" INTEGER NOT NULL,
    "kind" TEXT NOT NULL,
    "status" TEXT NOT NULL,
    "started_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "received_at" TEXT NOT NULL,
    "task_json" TEXT NOT NULL,
    CONSTRAINT "ck_receiver_background_tasks_generation" CHECK (generation >= 0),
    CONSTRAINT "FK_receiver_background_tasks_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE INDEX "IX_receiver_background_tasks_agent_id" ON "receiver_background_tasks" ("agent_id");

CREATE INDEX "IX_receiver_background_tasks_project_id_agent_id" ON "receiver_background_tasks" ("project_id", "agent_id");

CREATE INDEX "IX_receiver_background_tasks_project_id_branch_id" ON "receiver_background_tasks" ("project_id", "branch_id");

CREATE UNIQUE INDEX "IX_receiver_background_tasks_project_id_membership_id_branch_id_session_key_task_id" ON "receiver_background_tasks" ("project_id", "membership_id", "branch_id", "session_key", "task_id");
