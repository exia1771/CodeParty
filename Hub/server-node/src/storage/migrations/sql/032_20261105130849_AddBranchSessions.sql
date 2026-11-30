-- Migration 032: 20261105130849_AddBranchSessions

ALTER TABLE "receiver_turn_stops" ADD "branch_id" TEXT;

ALTER TABLE "projects" ADD "idle_close_minutes" INTEGER NOT NULL DEFAULT 30;

ALTER TABLE "project_members" ADD "session_activity_at" TEXT;

ALTER TABLE "project_members" ADD "session_close_reason" TEXT;

ALTER TABLE "project_members" ADD "session_closed_at" TEXT;

ALTER TABLE "inbox" ADD "branch_id" TEXT;

CREATE TABLE "branch_sessions" (
    "id" INTEGER NOT NULL CONSTRAINT "PK_branch_sessions" PRIMARY KEY AUTOINCREMENT,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "session_generation" INTEGER NOT NULL,
    "session_request_id" TEXT,
    "requested_workspace" TEXT,
    "history_after_event_seq" INTEGER NOT NULL,
    "workspace_receipt_json" TEXT,
    "session_mode" TEXT,
    "opened_at" TEXT NOT NULL,
    "session_closed_at" TEXT,
    "session_close_reason" TEXT,
    "session_activity_at" TEXT,
    "report_json" TEXT,
    "report_instance_id" TEXT,
    "reported_at" TEXT,
    "runtime_json" TEXT,
    CONSTRAINT "ck_branch_sessions_generation" CHECK (session_generation >= 0),
    CONSTRAINT "FK_branch_sessions_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE INDEX "IX_branch_sessions_agent_id" ON "branch_sessions" ("agent_id");

CREATE INDEX "IX_branch_sessions_connector_id" ON "branch_sessions" ("connector_id");

CREATE INDEX "IX_branch_sessions_project_id_agent_id" ON "branch_sessions" ("project_id", "agent_id");

CREATE INDEX "IX_branch_sessions_project_id_branch_id" ON "branch_sessions" ("project_id", "branch_id");

CREATE UNIQUE INDEX "IX_branch_sessions_project_id_membership_id_branch_id" ON "branch_sessions" ("project_id", "membership_id", "branch_id");
