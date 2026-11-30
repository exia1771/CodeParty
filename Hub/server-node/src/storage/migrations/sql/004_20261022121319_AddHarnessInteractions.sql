-- Migration 004: 20261022121319_AddHarnessInteractions

ALTER TABLE "messages" ADD "interaction_id" TEXT;

CREATE TABLE "interactions" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "message_id" TEXT NOT NULL,
    "requester_agent_id" TEXT NOT NULL,
    "requester_connector_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "kind" TEXT NOT NULL,
    "title" TEXT NOT NULL,
    "body" TEXT,
    "options_json" TEXT NOT NULL,
    "min_selections" INTEGER,
    "max_selections" INTEGER,
    "allow_text" INTEGER NOT NULL,
    "action_json" TEXT,
    "native_ref" TEXT NOT NULL,
    "task_id" TEXT,
    "run_id" TEXT,
    "state" TEXT NOT NULL,
    "close_reason" TEXT,
    "close_detail" TEXT,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "expires_at" TEXT NOT NULL,
    "closed_at" TEXT,
    "response_decision" TEXT,
    "response_option_ids_json" TEXT NOT NULL,
    "response_text" TEXT,
    "answered_by" TEXT,
    "answered_at" TEXT,
    "delivery_state" TEXT,
    "delivery_detail" TEXT,
    "delivery_updated_at" TEXT,
    CONSTRAINT "PK_interactions" PRIMARY KEY ("id"),
    CONSTRAINT "ck_interactions_state" CHECK (state IN ('pending', 'answered', 'closed')),
    CONSTRAINT "ck_interactions_version" CHECK (version >= 1),
    CONSTRAINT "FK_interactions_messages_message_id" FOREIGN KEY ("message_id") REFERENCES "messages" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_interactions_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_interactions_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_interactions_message_id" ON "interactions" ("message_id");

CREATE INDEX "IX_interactions_project_id_created_at_id" ON "interactions" ("project_id", "created_at", "id");

CREATE INDEX "IX_interactions_project_id_requester_connector_id_state" ON "interactions" ("project_id", "requester_connector_id", "state");

CREATE INDEX "IX_interactions_task_id" ON "interactions" ("task_id");
