-- Migration 023: 20261101073339_AddTaskAcceptanceCards

ALTER TABLE "projects" ADD "allow_harness_acceptance_requests" INTEGER NOT NULL DEFAULT 1;

ALTER TABLE "interactions" ADD "acceptance_json" TEXT;

ALTER TABLE "interactions" ADD "body_format" TEXT NOT NULL DEFAULT 'plain';
