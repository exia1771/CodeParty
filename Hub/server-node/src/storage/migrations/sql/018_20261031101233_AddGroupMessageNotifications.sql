-- Migration 018: 20261031101233_AddGroupMessageNotifications

ALTER TABLE "projects" ADD "notify_unmentioned_members" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "inbox" ADD "connector_id" TEXT;

ALTER TABLE "inbox" ADD "membership_id" TEXT;
