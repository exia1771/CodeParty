-- Migration 021: 20261101042342_AddTaskConversations

ALTER TABLE "tasks" ADD "archived_at" TEXT;

ALTER TABLE "projects" ADD "group_project_id" TEXT;

ALTER TABLE "projects" ADD "root_task_id" TEXT;

ALTER TABLE "projects" ADD "task_archived_at" TEXT;

ALTER TABLE "projects" ADD "task_description" TEXT;

ALTER TABLE "projects" ADD "task_directory_unavailable" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "projects" ADD "task_history" TEXT;

CREATE INDEX "IX_projects_group_project_id" ON "projects" ("group_project_id");

CREATE UNIQUE INDEX "IX_projects_root_task_id" ON "projects" ("root_task_id") WHERE root_task_id IS NOT NULL;
