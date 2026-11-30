-- Migration 028: 20261104153138_AddConversationBranchDeletion

ALTER TABLE "conversation_branches" ADD "deleted_at" TEXT;
