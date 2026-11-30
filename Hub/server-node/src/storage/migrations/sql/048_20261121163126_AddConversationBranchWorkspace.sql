-- Migration 048: 20261121163126_AddConversationBranchWorkspace

ALTER TABLE "project_members" ADD "session_workspace_override" TEXT;

ALTER TABLE "conversation_branches" ADD "workspace_path" TEXT;
