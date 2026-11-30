-- Migration 047: 20261120160225_AddReceiverLaunchIntentFields

ALTER TABLE "friend_clones" ADD "claimed_by_instance_id" TEXT;

ALTER TABLE "friend_clones" ADD "clone_connector_id" TEXT NOT NULL DEFAULT '';

ALTER TABLE "friend_clones" ADD "clone_membership_id" TEXT NOT NULL DEFAULT '';

ALTER TABLE "friend_clones" ADD "launch_expires_at" TEXT;

ALTER TABLE "friend_clones" ADD "source_connector_id" TEXT NOT NULL DEFAULT '';
