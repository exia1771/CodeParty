-- Migration 011: 20261024045119_AddProjectArchiveAndPin

ALTER TABLE "projects" ADD "archived_at" TEXT;

ALTER TABLE "projects" ADD "hidden_at" TEXT;

ALTER TABLE "projects" ADD "pinned_at" TEXT;
