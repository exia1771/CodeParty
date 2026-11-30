-- Migration 031: 20261105114201_AddSessionTasks

CREATE TABLE "session_tasks" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_session_tasks" PRIMARY KEY AUTOINCREMENT,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "session_key" TEXT NOT NULL,
    "origin" TEXT NOT NULL,
    "status" TEXT NOT NULL,
    "title" TEXT NOT NULL,
    "summary" TEXT,
    "scope_json" TEXT NOT NULL,
    "plan_json" TEXT,
    "started_at" TEXT NOT NULL,
    "ended_at" TEXT,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "ck_session_tasks_status" CHECK (status IN ('active','completed','abandoned','replaced','interrupted')),
    CONSTRAINT "FK_session_tasks_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE INDEX "IX_session_tasks_agent_id" ON "session_tasks" ("agent_id");

CREATE INDEX "IX_session_tasks_project_id_agent_id" ON "session_tasks" ("project_id", "agent_id");

CREATE INDEX "IX_session_tasks_project_id_branch_id_started_at" ON "session_tasks" ("project_id", "branch_id", "started_at");

CREATE UNIQUE INDEX "IX_session_tasks_task_id" ON "session_tasks" ("task_id");

CREATE UNIQUE INDEX "ux_session_tasks_active" ON "session_tasks" ("project_id", "membership_id", "branch_id") WHERE status = 'active';
