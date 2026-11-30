-- Migration 027: 20261103165148_AddConversationBranches

DROP INDEX "IX_receiver_work_project_id_membership_id";

ALTER TABLE "receiver_work" ADD "branch_id" TEXT NOT NULL DEFAULT '';

ALTER TABLE "receiver_model_settings" ADD "route_overrides_instance_id" TEXT;

ALTER TABLE "projects" ADD "active_branch_id" TEXT NOT NULL DEFAULT '';

ALTER TABLE "projects" ADD "branch_revision" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "model_override_json" TEXT;

ALTER TABLE "project_members" ADD "model_route_receipt_json" TEXT;

ALTER TABLE "project_members" ADD "model_route_revision" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "session_branch_id" TEXT;

ALTER TABLE "project_members" ADD "session_mode" TEXT;

ALTER TABLE "messages" ADD "branch_id" TEXT NOT NULL DEFAULT '';

ALTER TABLE "messages" ADD "context_branch_ids_json" TEXT;

CREATE TABLE "conversation_branches" (
    "branch_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "ordinal" INTEGER NOT NULL,
    "custom_title" TEXT,
    "auto_title" TEXT,
    "created_at" TEXT NOT NULL,
    "created_by_principal_id" TEXT NOT NULL,
    "activated_at" TEXT NOT NULL,
    "last_message_at" TEXT,
    "message_count" INTEGER NOT NULL,
    "version" INTEGER NOT NULL,
    CONSTRAINT "PK_conversation_branches" PRIMARY KEY ("branch_id"),
    CONSTRAINT "ck_conversation_branches_message_count" CHECK (message_count >= 0),
    CONSTRAINT "ck_conversation_branches_ordinal" CHECK (ordinal >= 1),
    CONSTRAINT "ck_conversation_branches_version" CHECK (version >= 1),
    CONSTRAINT "FK_conversation_branches_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

INSERT INTO "conversation_branches" ("branch_id", "project_id", "ordinal", "custom_title", "auto_title",
    "created_at", "created_by_principal_id", "activated_at", "last_message_at", "message_count", "version")
SELECT lower(hex(randomblob(4))) || '-' || lower(hex(randomblob(2))) || '-4' || substr(lower(hex(randomblob(2))), 2) || '-' ||
       substr('89ab', 1 + (abs(random()) % 4), 1) || substr(lower(hex(randomblob(2))), 2) || '-' || lower(hex(randomblob(6))),
       p."id", 1, NULL, NULL, p."created_at", 'migration', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
       (SELECT max(m."created_at") FROM "messages" AS m WHERE m."project_id" = p."id"),
       (SELECT count(*) FROM "messages" AS m WHERE m."project_id" = p."id"), 1
FROM "projects" AS p;

UPDATE "projects"
SET "active_branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "projects"."id" AND b."ordinal" = 1),
    "branch_revision" = 1;

UPDATE "messages"
SET "branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "messages"."project_id" AND b."ordinal" = 1);

UPDATE "receiver_work"
SET "branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "receiver_work"."project_id" AND b."ordinal" = 1);

CREATE UNIQUE INDEX "IX_receiver_work_project_id_membership_id_branch_id" ON "receiver_work" ("project_id", "membership_id", "branch_id");

CREATE INDEX "IX_messages_project_id_branch_id_created_at_id" ON "messages" ("project_id", "branch_id", "created_at", "id");

CREATE UNIQUE INDEX "IX_conversation_branches_project_id_ordinal" ON "conversation_branches" ("project_id", "ordinal");
