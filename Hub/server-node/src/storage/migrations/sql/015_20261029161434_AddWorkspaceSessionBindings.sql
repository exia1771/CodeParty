-- Migration 015: 20261029161434_AddWorkspaceSessionBindings

ALTER TABLE "project_members" ADD "history_after_event_seq" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "requested_workspace" TEXT;

ALTER TABLE "project_members" ADD "session_generation" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "project_members" ADD "session_request_id" TEXT;

ALTER TABLE "project_members" ADD "workspace_receipt_json" TEXT;
