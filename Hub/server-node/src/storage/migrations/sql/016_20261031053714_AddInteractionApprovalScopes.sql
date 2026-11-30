-- Migration 016: 20261031053714_AddInteractionApprovalScopes

ALTER TABLE "interactions" ADD "approval_options_json" TEXT NOT NULL DEFAULT '[]';

ALTER TABLE "interactions" ADD "receiver_context_json" TEXT;

ALTER TABLE "interactions" ADD "response_approval_option_id" TEXT;
