-- Migration 006: 20261022134334_AddFreeCollaboration

ALTER TABLE "reviews" ADD "self_review" INTEGER NOT NULL DEFAULT 0;

UPDATE reviews SET self_review = 1
WHERE EXISTS (
    SELECT 1 FROM artifacts
    JOIN runs ON runs.id = artifacts.run_id
    WHERE artifacts.id = reviews.artifact_id AND runs.agent_id = reviews.reviewer_agent_id);

ALTER TABLE "projects" ADD "execution_approval" TEXT NOT NULL DEFAULT 'not_required';

ALTER TABLE "projects" ADD "review_policy" TEXT NOT NULL DEFAULT 'independent';

UPDATE projects SET review_policy = 'flexible' WHERE direct_agent_id IS NOT NULL;

ALTER TABLE "messages" ADD "execution_approval_id" TEXT;

ALTER TABLE "messages" ADD "proposal_id" TEXT;

ALTER TABLE "artifacts" ADD "open_items_json" TEXT NOT NULL DEFAULT '[]';

ALTER TABLE "artifacts" ADD "summary" TEXT;

CREATE TABLE "execution_approvals" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "executor_agent_id" TEXT NOT NULL,
    "requested_by_agent_id" TEXT,
    "message_id" TEXT,
    "source" TEXT NOT NULL,
    "state" TEXT NOT NULL,
    "note" TEXT,
    "decision_note" TEXT,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "decided_at" TEXT,
    CONSTRAINT "PK_execution_approvals" PRIMARY KEY ("id"),
    CONSTRAINT "ck_execution_approvals_source" CHECK (source IN ('request', 'proposal')),
    CONSTRAINT "ck_execution_approvals_state" CHECK (state IN ('pending', 'approved', 'rejected', 'withdrawn', 'closed')),
    CONSTRAINT "ck_execution_approvals_version" CHECK (version >= 1),
    CONSTRAINT "FK_execution_approvals_agents_executor_agent_id" FOREIGN KEY ("executor_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_execution_approvals_messages_message_id" FOREIGN KEY ("message_id") REFERENCES "messages" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_execution_approvals_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_execution_approvals_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "task_proposals" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "message_id" TEXT NOT NULL,
    "proposer_agent_id" TEXT NOT NULL,
    "proposer_principal_id" TEXT NOT NULL,
    "title" TEXT NOT NULL,
    "description" TEXT NOT NULL,
    "acceptance_json" TEXT NOT NULL,
    "suggested_executor_agent_id" TEXT,
    "state" TEXT NOT NULL,
    "revision" INTEGER NOT NULL,
    "version" INTEGER NOT NULL,
    "task_id" TEXT,
    "execution_approval_id" TEXT,
    "decision_note" TEXT,
    "decided_at" TEXT,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_task_proposals" PRIMARY KEY ("id"),
    CONSTRAINT "ck_task_proposals_revision" CHECK (revision >= 1),
    CONSTRAINT "ck_task_proposals_state" CHECK (state IN ('pending', 'confirmed', 'declined', 'withdrawn')),
    CONSTRAINT "ck_task_proposals_version" CHECK (version >= 1),
    CONSTRAINT "FK_task_proposals_agents_proposer_agent_id" FOREIGN KEY ("proposer_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_task_proposals_messages_message_id" FOREIGN KEY ("message_id") REFERENCES "messages" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_task_proposals_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_task_proposals_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_execution_approvals_executor_agent_id" ON "execution_approvals" ("executor_agent_id");

CREATE INDEX "IX_execution_approvals_message_id" ON "execution_approvals" ("message_id");

CREATE INDEX "IX_execution_approvals_project_id_created_at_id" ON "execution_approvals" ("project_id", "created_at", "id");

CREATE INDEX "IX_execution_approvals_task_id_executor_agent_id" ON "execution_approvals" ("task_id", "executor_agent_id");

CREATE UNIQUE INDEX "ux_execution_approvals_pending" ON "execution_approvals" ("task_id", "executor_agent_id") WHERE state = 'pending';

CREATE UNIQUE INDEX "IX_task_proposals_message_id" ON "task_proposals" ("message_id");

CREATE INDEX "IX_task_proposals_project_id_created_at_id" ON "task_proposals" ("project_id", "created_at", "id");

CREATE INDEX "IX_task_proposals_proposer_agent_id" ON "task_proposals" ("proposer_agent_id");

CREATE INDEX "IX_task_proposals_task_id" ON "task_proposals" ("task_id");
