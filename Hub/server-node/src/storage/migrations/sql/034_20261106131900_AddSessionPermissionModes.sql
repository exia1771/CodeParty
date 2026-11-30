-- Migration 034: 20261106131900_AddSessionPermissionModes

ALTER TABLE "project_members" ADD "permission_mode" TEXT;

ALTER TABLE "branch_sessions" ADD "permission_mode" TEXT;
