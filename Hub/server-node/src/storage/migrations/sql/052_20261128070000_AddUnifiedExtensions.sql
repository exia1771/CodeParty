-- Migration 052: 20261128070000_AddUnifiedExtensions

ALTER TABLE "shared_mcps" ADD "enabled" INTEGER NOT NULL DEFAULT 1;

ALTER TABLE "messages" ADD "extension_mentions_json" TEXT;

CREATE TABLE "shared_skills" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "enabled" INTEGER NOT NULL DEFAULT 1,
    "display_name" TEXT NOT NULL,
    "description" TEXT,
    "definition_version" TEXT NOT NULL,
    "file_count" INTEGER NOT NULL,
    "total_bytes" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "deleted_at" TEXT,
    CONSTRAINT "PK_shared_skills" PRIMARY KEY ("id"),
    CONSTRAINT "ck_shared_skills_version" CHECK (version >= 1),
    CONSTRAINT "ck_shared_skills_file_count" CHECK (file_count >= 1),
    CONSTRAINT "ck_shared_skills_total_bytes" CHECK (total_bytes >= 0),
    CONSTRAINT "FK_shared_skills_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE TABLE "shared_skill_files" (
    "skill_id" TEXT NOT NULL,
    "path" TEXT NOT NULL,
    "content_base64" TEXT NOT NULL,
    "byte_size" INTEGER NOT NULL,
    "sha256" TEXT NOT NULL,
    CONSTRAINT "PK_shared_skill_files" PRIMARY KEY ("skill_id", "path"),
    CONSTRAINT "ck_shared_skill_files_byte_size" CHECK (byte_size >= 0),
    CONSTRAINT "FK_shared_skill_files_shared_skills_skill_id" FOREIGN KEY ("skill_id") REFERENCES "shared_skills" ("id") ON DELETE CASCADE
);

CREATE INDEX "IX_shared_skills_team_id" ON "shared_skills" ("team_id");
