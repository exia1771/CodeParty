-- Migration 003: 20261021181313_AddAutomaticParticipation

ALTER TABLE "project_members" ADD "membership_id" TEXT NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000';

UPDATE "project_members"
SET "membership_id" = lower(
    hex(randomblob(4)) || '-' ||
    hex(randomblob(2)) || '-4' ||
    substr(hex(randomblob(2)), 2) || '-' ||
    substr('89ab', 1 + (abs(random()) % 4), 1) ||
    substr(hex(randomblob(2)), 2) || '-' ||
    hex(randomblob(6)))
WHERE "membership_id" = '00000000-0000-0000-0000-000000000000';

ALTER TABLE "project_members" ADD "participation_connector_id" TEXT;

CREATE TABLE "participation_receipts" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "membership_id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "context_version" TEXT NOT NULL,
    "state" TEXT NOT NULL,
    "detail" TEXT,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_participation_receipts" PRIMARY KEY ("id"),
    CONSTRAINT "FK_participation_receipts_project_members_project_id_agent_id" FOREIGN KEY ("project_id", "agent_id") REFERENCES "project_members" ("project_id", "agent_id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_project_members_membership_id" ON "project_members" ("membership_id");

CREATE INDEX "IX_participation_receipts_project_id_agent_id" ON "participation_receipts" ("project_id", "agent_id");

CREATE UNIQUE INDEX "IX_participation_receipts_project_id_membership_id_connector_id" ON "participation_receipts" ("project_id", "membership_id", "connector_id");
