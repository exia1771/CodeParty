-- Migration 045: 20261120150746_AddInteractionSteps

ALTER TABLE "interactions" ADD "response_step_answers_json" TEXT;

ALTER TABLE "interactions" ADD "steps_json" TEXT;
