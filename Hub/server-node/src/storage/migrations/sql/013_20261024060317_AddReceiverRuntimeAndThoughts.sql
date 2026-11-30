-- Migration 013: 20261024060317_AddReceiverRuntimeAndThoughts

ALTER TABLE "receiver_reports" ADD "runtime_json" TEXT;

ALTER TABLE "receiver_reports" ADD "runtime_observed_at" TEXT;

ALTER TABLE "agents" ADD "show_thoughts" INTEGER NOT NULL DEFAULT 1;

CREATE TABLE "message_thoughts" (
    "message_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "text" TEXT NOT NULL,
    "chunk_count" INTEGER NOT NULL,
    "truncated" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_message_thoughts" PRIMARY KEY ("message_id"),
    CONSTRAINT "ck_message_thoughts_chunk_count" CHECK (chunk_count >= 0),
    CONSTRAINT "ck_message_thoughts_truncated" CHECK (truncated IN (0, 1)),
    CONSTRAINT "FK_message_thoughts_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_message_thoughts_messages_message_id" FOREIGN KEY ("message_id") REFERENCES "messages" ("id") ON DELETE CASCADE,
    CONSTRAINT "FK_message_thoughts_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_message_thoughts_agent_id" ON "message_thoughts" ("agent_id");

CREATE INDEX "IX_message_thoughts_project_id" ON "message_thoughts" ("project_id");
