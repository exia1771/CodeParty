-- Migration 035: 20261107070815_AddTeamUserCallName

ALTER TABLE "teams" ADD "user_call_name" TEXT;
