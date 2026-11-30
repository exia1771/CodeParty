-- Migration 024: 20261101133056_AddReceiverExtensions

ALTER TABLE "project_members" ADD "extension_selection_json" TEXT;

CREATE TABLE "receiver_extension_catalogs" (
    "connector_id" TEXT NOT NULL,
    "installation_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "access_token_id" TEXT NOT NULL,
    "catalog_version" TEXT NOT NULL,
    "catalog_json" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_extension_catalogs" PRIMARY KEY ("connector_id"),
    CONSTRAINT "FK_receiver_extension_catalogs_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);
