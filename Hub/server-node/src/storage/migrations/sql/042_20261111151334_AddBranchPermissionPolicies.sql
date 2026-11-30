-- Migration 042: 20261111151334_AddBranchPermissionPolicies

ALTER TABLE "conversation_branches" ADD "default_permission_mode" TEXT;

ALTER TABLE "conversation_branches" ADD "permission_settings_version" INTEGER NOT NULL DEFAULT 0;

CREATE TABLE "branch_permission_overrides" (
    "branch_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "permission_mode" TEXT NOT NULL,
    CONSTRAINT "PK_branch_permission_overrides" PRIMARY KEY ("branch_id", "membership_id"),
    CONSTRAINT "ck_branch_permission_overrides_mode" CHECK (permission_mode IN ('workspace_write','full_access')),
    CONSTRAINT "FK_branch_permission_overrides_conversation_branches_branch_id" FOREIGN KEY ("branch_id") REFERENCES "conversation_branches" ("branch_id") ON DELETE RESTRICT,
    CONSTRAINT "FK_branch_permission_overrides_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_branch_permission_overrides_project_id" ON "branch_permission_overrides" ("project_id");

INSERT OR IGNORE INTO branch_permission_overrides (branch_id, membership_id, project_id, permission_mode)
SELECT COALESCE(m.session_branch_id, p.active_branch_id), m.membership_id, m.project_id, m.permission_mode
FROM project_members AS m JOIN projects AS p ON p.id = m.project_id
WHERE m.permission_mode IS NOT NULL;
INSERT OR IGNORE INTO branch_permission_overrides (branch_id, membership_id, project_id, permission_mode)
SELECT branch_id, membership_id, project_id, permission_mode FROM branch_sessions
WHERE permission_mode IS NOT NULL;
