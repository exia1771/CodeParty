-- Migration 014: 20261025060702_AddMessageAttachments

CREATE TABLE "message_attachments" (
    "id" TEXT NOT NULL,
    "message_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "ordinal" INTEGER NOT NULL,
    "kind" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "media_type" TEXT NOT NULL,
    "byte_size" INTEGER NOT NULL,
    "sha256" TEXT NOT NULL,
    "storage_ref" TEXT NOT NULL,
    "width" INTEGER,
    "height" INTEGER,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_message_attachments" PRIMARY KEY ("id"),
    CONSTRAINT "ck_message_attachments_byte_size" CHECK (byte_size >= 0),
    CONSTRAINT "ck_message_attachments_kind" CHECK (kind IN ('image', 'file')),
    CONSTRAINT "ck_message_attachments_ordinal" CHECK (ordinal >= 0),
    CONSTRAINT "FK_message_attachments_messages_message_id" FOREIGN KEY ("message_id") REFERENCES "messages" ("id") ON DELETE CASCADE,
    CONSTRAINT "FK_message_attachments_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_message_attachments_message_id_ordinal" ON "message_attachments" ("message_id", "ordinal");

CREATE INDEX "IX_message_attachments_project_id" ON "message_attachments" ("project_id");
