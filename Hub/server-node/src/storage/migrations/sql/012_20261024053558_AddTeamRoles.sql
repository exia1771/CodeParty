-- Migration 012: 20261024053558_AddTeamRoles

CREATE TABLE "team_roles" (
    "team_id" TEXT NOT NULL,
    "role_key" TEXT NOT NULL,
    "display_name" TEXT NOT NULL,
    "prompt" TEXT NOT NULL,
    "permission_preset" TEXT NOT NULL,
    "built_in" INTEGER NOT NULL,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_team_roles" PRIMARY KEY ("team_id", "role_key"),
    CONSTRAINT "ck_team_roles_built_in" CHECK (built_in IN (0, 1)),
    CONSTRAINT "ck_team_roles_version" CHECK (version >= 1),
    CONSTRAINT "FK_team_roles_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_team_roles_team_id_display_name" ON "team_roles" ("team_id", "display_name");

INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at)
SELECT id, 'lead', '委托人', '', 'full', 1, 1, created_at, created_at FROM teams
UNION ALL
SELECT id, 'developer', '开发', '', 'collaborate', 1, 1, created_at, created_at FROM teams
UNION ALL
SELECT id, 'reviewer', '裁定官', '', 'chat_review', 1, 1, created_at, created_at FROM teams;
