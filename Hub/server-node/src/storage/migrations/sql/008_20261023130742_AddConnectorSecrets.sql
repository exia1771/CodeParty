-- Migration 008: 20261023130742_AddConnectorSecrets

CREATE TABLE "connector_secrets" (
    "connector_id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "ciphertext" BLOB NOT NULL,
    "created_at" TEXT NOT NULL,
    "updated_at" TEXT NOT NULL,
    "last_read_at" TEXT,
    CONSTRAINT "PK_connector_secrets" PRIMARY KEY ("connector_id", "name"),
    CONSTRAINT "FK_connector_secrets_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);
