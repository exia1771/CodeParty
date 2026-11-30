-- Migration 039: 20261110110216_BranchRouteModelSettings

ALTER TABLE "conversation_branches" ADD "history_cleared_after_seq" INTEGER NOT NULL DEFAULT 0;

CREATE TABLE "ef_temp_conversation_branches" (
    "branch_id" TEXT NOT NULL,
    "activated_at" TEXT NOT NULL,
    "auto_title" TEXT NULL,
    "created_at" TEXT NOT NULL,
    "created_by_principal_id" TEXT NOT NULL,
    "custom_title" TEXT NULL,
    "deleted_at" TEXT NULL,
    "history_cleared_after_seq" INTEGER NOT NULL DEFAULT 0,
    "last_message_at" TEXT NULL,
    "message_count" INTEGER NOT NULL,
    "notify_unmentioned_members" INTEGER NOT NULL DEFAULT 0,
    "ordinal" INTEGER NOT NULL,
    "project_id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    CONSTRAINT "PK_conversation_branches" PRIMARY KEY ("branch_id"),
    CONSTRAINT "ck_conversation_branches_history_cleared" CHECK (history_cleared_after_seq >= 0),
    CONSTRAINT "ck_conversation_branches_message_count" CHECK (message_count >= 0),
    CONSTRAINT "ck_conversation_branches_ordinal" CHECK (ordinal >= 1),
    CONSTRAINT "ck_conversation_branches_version" CHECK (version >= 1),
    CONSTRAINT "FK_conversation_branches_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);
INSERT INTO "ef_temp_conversation_branches" ("branch_id", "activated_at", "auto_title", "created_at", "created_by_principal_id", "custom_title", "deleted_at", "history_cleared_after_seq", "last_message_at", "message_count", "notify_unmentioned_members", "ordinal", "project_id", "version")
SELECT "branch_id", "activated_at", "auto_title", "created_at", "created_by_principal_id", "custom_title", "deleted_at", "history_cleared_after_seq", "last_message_at", "message_count", "notify_unmentioned_members", "ordinal", "project_id", "version"
FROM "conversation_branches";
DROP TABLE "conversation_branches";
ALTER TABLE "ef_temp_conversation_branches" RENAME TO "conversation_branches";
CREATE UNIQUE INDEX "IX_conversation_branches_project_id_ordinal" ON "conversation_branches" ("project_id", "ordinal");

CREATE TABLE "branch_route_model_settings" (
    "project_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "revision" INTEGER NOT NULL,
    "override_json" TEXT,
    "receipt_json" TEXT,
    CONSTRAINT "PK_branch_route_model_settings" PRIMARY KEY ("project_id", "membership_id", "branch_id"),
    CONSTRAINT "ck_branch_route_model_settings_revision" CHECK (revision >= 0),
    CONSTRAINT "FK_branch_route_model_settings_conversation_branches_branch_id" FOREIGN KEY ("branch_id") REFERENCES "conversation_branches" ("branch_id") ON DELETE CASCADE
);

CREATE INDEX "IX_branch_route_model_settings_branch_id" ON "branch_route_model_settings" ("branch_id");

CREATE INDEX "IX_branch_route_model_settings_connector_id" ON "branch_route_model_settings" ("connector_id");

INSERT INTO branch_route_model_settings
    (project_id, membership_id, branch_id, connector_id, revision, override_json, receipt_json)
SELECT member.project_id, member.membership_id,
       COALESCE(member.session_branch_id, project.active_branch_id),
       member.participation_connector_id, member.model_route_revision,
       member.model_override_json, member.model_route_receipt_json
FROM project_members AS member
JOIN projects AS project ON project.id = member.project_id
JOIN conversation_branches AS branch
  ON branch.branch_id = COALESCE(member.session_branch_id, project.active_branch_id)
WHERE member.model_route_revision > 0
  AND member.participation_connector_id IS NOT NULL
  AND branch.deleted_at IS NULL;
