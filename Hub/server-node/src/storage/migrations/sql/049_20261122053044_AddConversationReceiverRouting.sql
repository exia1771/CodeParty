-- Migration 049: 20261122053044_AddConversationReceiverRouting

ALTER TABLE "project_members" ADD "receiver_routing_automatic" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "receiver_routing_revision" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "connectors" ADD "display_name" TEXT;

ALTER TABLE "connectors" ADD "local_workspace_root" TEXT;
