-- Migration 017: 20261031063206_AddInteractionOperationApprovals

ALTER TABLE "interactions" ADD "operation_actions_json" TEXT NOT NULL DEFAULT '{}';

ALTER TABLE "interactions" ADD "operation_context_json" TEXT;

ALTER TABLE "interactions" ADD "operation_state" TEXT;
