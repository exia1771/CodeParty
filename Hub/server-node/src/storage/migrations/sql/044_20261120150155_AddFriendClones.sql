-- Migration 044: 20261120150155_AddFriendClones

ALTER TABLE "project_members" ADD "scope_branch_id" TEXT;

CREATE TABLE "friend_clone_names" (
    "project_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "name_key" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    CONSTRAINT "PK_friend_clone_names" PRIMARY KEY ("project_id", "branch_id", "name_key"),
    CONSTRAINT "FK_friend_clone_names_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT
);

CREATE TABLE "friend_clones" (
    "agent_id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "branch_id" TEXT NOT NULL,
    "source_agent_id" TEXT NOT NULL,
    "source_membership_id" TEXT NOT NULL,
    "created_by_membership_id" TEXT NOT NULL,
    "created_by_agent_id" TEXT,
    "created_at" TEXT NOT NULL,
    "start_state" TEXT NOT NULL,
    "start_detail" TEXT,
    "launch_host_key" TEXT,
    "launch_workspace" TEXT,
    CONSTRAINT "PK_friend_clones" PRIMARY KEY ("agent_id"),
    CONSTRAINT "FK_friend_clones_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT
);

CREATE UNIQUE INDEX "IX_receiver_usage_entries_connector_id_session_key_turn_key" ON "receiver_usage_entries" ("connector_id", "session_key", "turn_key");

CREATE INDEX "IX_project_members_scope_branch_id" ON "project_members" ("scope_branch_id");

CREATE INDEX "IX_friend_clone_names_agent_id" ON "friend_clone_names" ("agent_id");

CREATE INDEX "IX_friend_clones_project_id_branch_id" ON "friend_clones" ("project_id", "branch_id");
