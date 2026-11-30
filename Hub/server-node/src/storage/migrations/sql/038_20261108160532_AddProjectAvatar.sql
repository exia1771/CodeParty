-- Migration 038: 20261108160532_AddProjectAvatar

ALTER TABLE "projects" ADD "avatar_ref" TEXT;
