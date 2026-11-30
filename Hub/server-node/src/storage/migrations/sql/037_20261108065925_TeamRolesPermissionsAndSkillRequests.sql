-- Migration 037: 20261108065925_TeamRolesPermissionsAndSkillRequests

ALTER TABLE "team_roles" ADD "permissions" TEXT NOT NULL DEFAULT '[]';

UPDATE team_roles SET permissions = CASE permission_preset
    WHEN 'chat' THEN '["messages.send"]'
    WHEN 'chat_review' THEN '["messages.send","reviews.submit"]'
    WHEN 'collaborate' THEN '["messages.send","runs.execute","tasks.create","tasks.delegate","reviews.submit"]'
    WHEN 'full' THEN '["messages.send","runs.execute","tasks.create","tasks.delegate","tasks.finalize","tasks.control","reviews.submit"]'
    ELSE '[]'
END;

CREATE TABLE _builtin_role_migration AS
SELECT team_id,
       role_key AS old_key,
       'custom-' || substr(lower(hex(team_id)), 1, 8) || '-' || role_key AS new_key,
       display_name, prompt, permission_preset, permissions, version, created_at, updated_at
FROM team_roles
WHERE built_in = 1
  AND (prompt <> ''
       OR (role_key = 'lead' AND display_name <> '委托人')
       OR (role_key = 'developer' AND display_name <> '开发')
       OR (role_key = 'reviewer' AND display_name <> '裁定官'));

UPDATE agents
SET role = (SELECT m.new_key FROM _builtin_role_migration m
            WHERE m.team_id = agents.team_id AND m.old_key = agents.role)
WHERE EXISTS (SELECT 1 FROM _builtin_role_migration m
              WHERE m.team_id = agents.team_id AND m.old_key = agents.role);

DELETE FROM team_roles WHERE built_in = 1;

INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, permissions, built_in, version, created_at, updated_at)
SELECT team_id, new_key, display_name, prompt, permission_preset, permissions, 0, version, created_at, updated_at
FROM _builtin_role_migration;

DROP TABLE _builtin_role_migration;

-- Everyone else who held an unmodified built-in role is now 无角色. Their
-- permissions_json is intentionally untouched.
UPDATE agents SET role = '' WHERE role IN ('lead', 'developer', 'reviewer');

CREATE TABLE "ef_temp_team_roles" (
    "team_id" TEXT NOT NULL,
    "role_key" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    "display_name" TEXT NOT NULL,
    "permissions" TEXT NOT NULL,
    "prompt" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    CONSTRAINT "PK_team_roles" PRIMARY KEY ("team_id", "role_key"),
    CONSTRAINT "ck_team_roles_version" CHECK (version >= 1),
    CONSTRAINT "FK_team_roles_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);
INSERT INTO "ef_temp_team_roles" ("team_id", "role_key", "created_at", "display_name", "permissions", "prompt", "updated_at", "version")
SELECT "team_id", "role_key", "created_at", "display_name", "permissions", "prompt", "updated_at", "version"
FROM "team_roles";
DROP TABLE "team_roles";
ALTER TABLE "ef_temp_team_roles" RENAME TO "team_roles";
CREATE UNIQUE INDEX "IX_team_roles_team_id_display_name" ON "team_roles" ("team_id", "display_name");

ALTER TABLE "receiver_extension_catalogs" ADD "skill_requests_supported" INTEGER NOT NULL DEFAULT 0;

CREATE TABLE "receiver_skill_requests" (
    "id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "path" TEXT NOT NULL,
    "display_name" TEXT,
    "description" TEXT,
    "status" TEXT NOT NULL,
    "error" TEXT,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_skill_requests" PRIMARY KEY ("id"),
    CONSTRAINT "ck_receiver_skill_requests_status" CHECK (status IN ('pending', 'saved', 'failed', 'unsupported')),
    CONSTRAINT "FK_receiver_skill_requests_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_receiver_skill_requests_connector_id_created_at" ON "receiver_skill_requests" ("connector_id", "created_at");
