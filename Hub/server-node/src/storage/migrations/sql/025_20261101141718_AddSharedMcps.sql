-- Migration 025: 20261101141718_AddSharedMcps

CREATE TABLE "shared_mcps" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "display_name" TEXT NOT NULL,
    "description" TEXT,
    "configuration_json" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "deleted_at" TEXT,
    CONSTRAINT "PK_shared_mcps" PRIMARY KEY ("id"),
    CONSTRAINT "ck_shared_mcps_version" CHECK (version >= 1),
    CONSTRAINT "FK_shared_mcps_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_shared_mcps_team_id" ON "shared_mcps" ("team_id");
