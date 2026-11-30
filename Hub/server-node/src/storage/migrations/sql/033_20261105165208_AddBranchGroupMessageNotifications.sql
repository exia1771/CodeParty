-- Migration 033: 20261105165208_AddBranchGroupMessageNotifications

ALTER TABLE "conversation_branches" ADD "notify_unmentioned_members" INTEGER NOT NULL DEFAULT 0;

UPDATE conversation_branches
SET notify_unmentioned_members = 1
WHERE deleted_at IS NULL AND EXISTS (
    SELECT 1 FROM projects
    WHERE projects.id = conversation_branches.project_id
      AND projects.direct_agent_id IS NULL
      AND projects.notify_unmentioned_members = 1
);
