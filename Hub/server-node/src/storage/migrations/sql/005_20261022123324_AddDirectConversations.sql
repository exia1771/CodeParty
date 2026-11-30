-- Migration 005: 20261022123324_AddDirectConversations

ALTER TABLE "projects" ADD "conversation_kind" TEXT NOT NULL DEFAULT 'group';

ALTER TABLE "projects" ADD "direct_agent_id" TEXT;

ALTER TABLE "messages" ADD "reply_to_message_id" TEXT;

UPDATE messages SET reply_to_message_id = parent_message_id WHERE parent_message_id IS NOT NULL;

CREATE UNIQUE INDEX "IX_projects_team_id_direct_agent_id" ON "projects" ("team_id", "direct_agent_id") WHERE direct_agent_id IS NOT NULL;
