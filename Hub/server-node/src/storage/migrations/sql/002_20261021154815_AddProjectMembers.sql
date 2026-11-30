-- Migration 002: 20261021154815_AddProjectMembers

CREATE TABLE "project_members" (
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "joined_at" TEXT NOT NULL,
    "added_by_principal_id" TEXT NOT NULL,
    CONSTRAINT "PK_project_members" PRIMARY KEY ("project_id", "agent_id"),
    CONSTRAINT "FK_project_members_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_project_members_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_project_members_agent_id" ON "project_members" ("agent_id");

CREATE INDEX "IX_project_members_project_id" ON "project_members" ("project_id");

INSERT INTO "project_members" ("project_id", "agent_id", "joined_at", "added_by_principal_id")
SELECT p."id", a."id", strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), 'migration'
FROM "projects" AS p
JOIN "agents" AS a ON a."team_id" = p."team_id"
WHERE a."archived" = 0;
