-- Migration 019: 20261031113514_AddReceiverModelSettings

CREATE TABLE "receiver_model_settings" (
    "connector_id" TEXT NOT NULL,
    "installation_id" TEXT NOT NULL,
    "receiver_instance_id" TEXT NOT NULL,
    "access_token_id" TEXT NOT NULL,
    "catalog_version" TEXT NOT NULL,
    "catalog_json" TEXT NOT NULL,
    "revision" INTEGER NOT NULL,
    "desired_json" TEXT,
    "receipt_json" TEXT,
    "updated_at" TEXT NOT NULL,
    CONSTRAINT "PK_receiver_model_settings" PRIMARY KEY ("connector_id"),
    CONSTRAINT "ck_receiver_model_settings_revision" CHECK (revision >= 0),
    CONSTRAINT "FK_receiver_model_settings_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE CASCADE
);
