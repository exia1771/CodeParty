-- Migration 040: 20261110153000_LivePermissionModes

ALTER TABLE "project_members" ADD "permission_revision" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "branch_sessions" ADD "permission_revision" INTEGER NOT NULL DEFAULT 0;
