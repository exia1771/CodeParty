-- Migration 029: 20261104154937_AddBranchBrowsingPreference

ALTER TABLE "projects" ADD "switch_harness_on_branch_view" INTEGER NOT NULL DEFAULT 0;
