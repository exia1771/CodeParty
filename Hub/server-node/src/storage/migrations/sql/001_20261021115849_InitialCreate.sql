-- Migration 001: 20261021115849_InitialCreate

CREATE TABLE "commands" (
    "id" TEXT NOT NULL,
    "principal_id" TEXT NOT NULL,
    "operation" TEXT NOT NULL,
    "idempotency_key" TEXT NOT NULL,
    "request_hash" TEXT NOT NULL,
    "response_json" TEXT NOT NULL,
    "event_cursor" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_commands" PRIMARY KEY ("id")
);

CREATE TABLE "teams" (
    "id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_teams" PRIMARY KEY ("id")
);

CREATE TABLE "agents" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "role" TEXT NOT NULL,
    "responsibilities" TEXT NOT NULL,
    "avatar_ref" TEXT,
    "permissions_json" TEXT NOT NULL,
    "archived" INTEGER NOT NULL,
    "version" INTEGER NOT NULL,
    CONSTRAINT "PK_agents" PRIMARY KEY ("id"),
    CONSTRAINT "ck_agents_archived" CHECK (archived IN (0, 1)),
    CONSTRAINT "ck_agents_version" CHECK (version >= 1),
    CONSTRAINT "FK_agents_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE TABLE "projects" (
    "id" TEXT NOT NULL,
    "team_id" TEXT NOT NULL,
    "name" TEXT NOT NULL,
    "repository" TEXT,
    "default_branch" TEXT,
    "dispatch_paused" INTEGER NOT NULL,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_projects" PRIMARY KEY ("id"),
    CONSTRAINT "ck_projects_dispatch_paused" CHECK (dispatch_paused IN (0, 1)),
    CONSTRAINT "ck_projects_version" CHECK (version >= 1),
    CONSTRAINT "FK_projects_teams_team_id" FOREIGN KEY ("team_id") REFERENCES "teams" ("id") ON DELETE RESTRICT
);

CREATE TABLE "connectors" (
    "id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "project_allowlist_json" TEXT NOT NULL,
    "entry_type" TEXT NOT NULL,
    "capabilities_json" TEXT NOT NULL,
    "harness_name" TEXT,
    "harness_version" TEXT,
    "last_seen_at" TEXT,
    "revoked_at" TEXT,
    CONSTRAINT "PK_connectors" PRIMARY KEY ("id"),
    CONSTRAINT "FK_connectors_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT
);

CREATE TABLE "events" (
    "seq" INTEGER NOT NULL CONSTRAINT "PK_events" PRIMARY KEY AUTOINCREMENT,
    "event_id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "type" TEXT NOT NULL,
    "entity_id" TEXT NOT NULL,
    "entity_version" INTEGER,
    "payload_json" TEXT NOT NULL,
    "caused_by_command_id" TEXT,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "FK_events_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE TABLE "tasks" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "parent_task_id" TEXT,
    "root_task_id" TEXT NOT NULL,
    "title" TEXT NOT NULL,
    "description" TEXT NOT NULL,
    "acceptance_json" TEXT NOT NULL,
    "owner_agent_id" TEXT,
    "state" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "blocking_reason" TEXT,
    "current_artifact_id" TEXT,
    "required_checks_json" TEXT NOT NULL,
    "created_by" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_tasks" PRIMARY KEY ("id"),
    CONSTRAINT "ck_tasks_version" CHECK (version >= 1),
    CONSTRAINT "FK_tasks_agents_owner_agent_id" FOREIGN KEY ("owner_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_tasks_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_tasks_tasks_parent_task_id" FOREIGN KEY ("parent_task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_tasks_tasks_root_task_id" FOREIGN KEY ("root_task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "access_tokens" (
    "id" TEXT NOT NULL,
    "connector_id" TEXT NOT NULL,
    "token_digest" TEXT NOT NULL,
    "expires_at" TEXT,
    "revoked_at" TEXT,
    CONSTRAINT "PK_access_tokens" PRIMARY KEY ("id"),
    CONSTRAINT "FK_access_tokens_connectors_connector_id" FOREIGN KEY ("connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT
);

CREATE TABLE "inbox" (
    "id" TEXT NOT NULL,
    "recipient_agent_id" TEXT NOT NULL,
    "event_seq" INTEGER NOT NULL,
    "acknowledged_at" TEXT,
    CONSTRAINT "PK_inbox" PRIMARY KEY ("id"),
    CONSTRAINT "FK_inbox_agents_recipient_agent_id" FOREIGN KEY ("recipient_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_inbox_events_event_seq" FOREIGN KEY ("event_seq") REFERENCES "events" ("seq") ON DELETE RESTRICT
);

CREATE TABLE "handoffs" (
    "id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "from_agent_id" TEXT NOT NULL,
    "to_agent_id" TEXT NOT NULL,
    "context_json" TEXT NOT NULL,
    "state" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "resolved_at" TEXT,
    CONSTRAINT "PK_handoffs" PRIMARY KEY ("id"),
    CONSTRAINT "ck_handoffs_version" CHECK (version >= 1),
    CONSTRAINT "FK_handoffs_agents_from_agent_id" FOREIGN KEY ("from_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_handoffs_agents_to_agent_id" FOREIGN KEY ("to_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_handoffs_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "messages" (
    "id" TEXT NOT NULL,
    "project_id" TEXT NOT NULL,
    "author_principal_id" TEXT NOT NULL,
    "author_agent_id" TEXT,
    "parent_message_id" TEXT,
    "task_id" TEXT,
    "kind" TEXT NOT NULL,
    "body" TEXT NOT NULL,
    "mentions_json" TEXT NOT NULL,
    "client_message_id" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_messages" PRIMARY KEY ("id"),
    CONSTRAINT "FK_messages_messages_parent_message_id" FOREIGN KEY ("parent_message_id") REFERENCES "messages" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_messages_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_messages_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "task_dependencies" (
    "task_id" TEXT NOT NULL,
    "depends_on_id" TEXT NOT NULL,
    CONSTRAINT "PK_task_dependencies" PRIMARY KEY ("task_id", "depends_on_id"),
    CONSTRAINT "FK_task_dependencies_tasks_depends_on_id" FOREIGN KEY ("depends_on_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_task_dependencies_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "task_waits" (
    "id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "question" TEXT NOT NULL,
    "target_agent_id" TEXT NOT NULL,
    "answer" TEXT,
    "status" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    "answered_at" TEXT,
    CONSTRAINT "PK_task_waits" PRIMARY KEY ("id"),
    CONSTRAINT "FK_task_waits_agents_target_agent_id" FOREIGN KEY ("target_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_task_waits_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "artifacts" (
    "id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "run_id" TEXT NOT NULL,
    "revision_digest" TEXT NOT NULL,
    "base_revision" TEXT NOT NULL,
    "repository" TEXT,
    "location" TEXT NOT NULL,
    "evidence_json" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_artifacts" PRIMARY KEY ("id"),
    CONSTRAINT "FK_artifacts_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_artifacts_runs_run_id" FOREIGN KEY ("run_id") REFERENCES "runs" ("id") ON DELETE RESTRICT
);

CREATE TABLE "reviews" (
    "id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "artifact_id" TEXT NOT NULL,
    "reviewer_agent_id" TEXT NOT NULL,
    "state" TEXT NOT NULL,
    "verdict" TEXT,
    "findings_json" TEXT NOT NULL,
    "version" INTEGER NOT NULL,
    "created_at" TEXT NOT NULL,
    "submitted_at" TEXT,
    CONSTRAINT "PK_reviews" PRIMARY KEY ("id"),
    CONSTRAINT "ck_reviews_version" CHECK (version >= 1),
    CONSTRAINT "FK_reviews_agents_reviewer_agent_id" FOREIGN KEY ("reviewer_agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_reviews_artifacts_artifact_id" FOREIGN KEY ("artifact_id") REFERENCES "artifacts" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_reviews_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "runs" (
    "id" TEXT NOT NULL,
    "task_id" TEXT NOT NULL,
    "agent_id" TEXT NOT NULL,
    "reporter_connector_id" TEXT NOT NULL,
    "attempt_number" INTEGER NOT NULL,
    "execution_state" TEXT NOT NULL,
    "external_reference" TEXT,
    "resource_id" TEXT,
    "base_artifact_id" TEXT,
    "confirmation_source" TEXT,
    "started_at" TEXT,
    "ended_at" TEXT,
    "public_summary" TEXT,
    CONSTRAINT "PK_runs" PRIMARY KEY ("id"),
    CONSTRAINT "ck_runs_attempt" CHECK (attempt_number >= 1),
    CONSTRAINT "FK_runs_agents_agent_id" FOREIGN KEY ("agent_id") REFERENCES "agents" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_runs_artifacts_base_artifact_id" FOREIGN KEY ("base_artifact_id") REFERENCES "artifacts" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_runs_connectors_reporter_connector_id" FOREIGN KEY ("reporter_connector_id") REFERENCES "connectors" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_runs_tasks_task_id" FOREIGN KEY ("task_id") REFERENCES "tasks" ("id") ON DELETE RESTRICT
);

CREATE TABLE "execution_spans" (
    "id" TEXT NOT NULL,
    "run_id" TEXT NOT NULL,
    "parent_span_id" TEXT,
    "kind" TEXT NOT NULL,
    "label" TEXT NOT NULL,
    "external_reference" TEXT,
    "latest_seq" INTEGER NOT NULL,
    "latest_report_json" TEXT,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_execution_spans" PRIMARY KEY ("id"),
    CONSTRAINT "ck_spans_latest_seq" CHECK (latest_seq >= 0),
    CONSTRAINT "FK_execution_spans_execution_spans_parent_span_id" FOREIGN KEY ("parent_span_id") REFERENCES "execution_spans" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_execution_spans_runs_run_id" FOREIGN KEY ("run_id") REFERENCES "runs" ("id") ON DELETE RESTRICT
);

CREATE TABLE "resource_claims" (
    "project_id" TEXT NOT NULL,
    "resource_id" TEXT NOT NULL,
    "run_id" TEXT NOT NULL,
    "created_at" TEXT NOT NULL,
    CONSTRAINT "PK_resource_claims" PRIMARY KEY ("project_id", "resource_id"),
    CONSTRAINT "FK_resource_claims_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_resource_claims_runs_run_id" FOREIGN KEY ("run_id") REFERENCES "runs" ("id") ON DELETE RESTRICT
);

CREATE TABLE "telemetry_reports" (
    "span_id" TEXT NOT NULL,
    "seq" INTEGER NOT NULL,
    "report_id" TEXT NOT NULL,
    "canonical_hash" TEXT NOT NULL,
    "report_json" TEXT NOT NULL,
    "received_at" TEXT NOT NULL,
    CONSTRAINT "PK_telemetry_reports" PRIMARY KEY ("span_id", "seq"),
    CONSTRAINT "ck_telemetry_seq" CHECK (seq >= 1),
    CONSTRAINT "FK_telemetry_reports_execution_spans_span_id" FOREIGN KEY ("span_id") REFERENCES "execution_spans" ("id") ON DELETE RESTRICT
);

CREATE TABLE "usage_groups" (
    "project_id" TEXT NOT NULL,
    "usage_group_id" TEXT NOT NULL,
    "owner_span_id" TEXT NOT NULL,
    CONSTRAINT "PK_usage_groups" PRIMARY KEY ("project_id", "usage_group_id"),
    CONSTRAINT "FK_usage_groups_execution_spans_owner_span_id" FOREIGN KEY ("owner_span_id") REFERENCES "execution_spans" ("id") ON DELETE RESTRICT,
    CONSTRAINT "FK_usage_groups_projects_project_id" FOREIGN KEY ("project_id") REFERENCES "projects" ("id") ON DELETE RESTRICT
);

CREATE INDEX "IX_access_tokens_connector_id" ON "access_tokens" ("connector_id");

CREATE UNIQUE INDEX "IX_access_tokens_token_digest" ON "access_tokens" ("token_digest");

CREATE INDEX "IX_agents_team_id" ON "agents" ("team_id");

CREATE INDEX "IX_artifacts_run_id" ON "artifacts" ("run_id");

CREATE INDEX "IX_artifacts_task_id" ON "artifacts" ("task_id");

CREATE UNIQUE INDEX "IX_commands_principal_id_idempotency_key" ON "commands" ("principal_id", "idempotency_key");

CREATE INDEX "IX_connectors_agent_id" ON "connectors" ("agent_id");

CREATE UNIQUE INDEX "IX_events_event_id" ON "events" ("event_id");

CREATE INDEX "IX_events_project_id_seq" ON "events" ("project_id", "seq");

CREATE INDEX "IX_execution_spans_parent_span_id" ON "execution_spans" ("parent_span_id");

CREATE INDEX "IX_execution_spans_run_id_parent_span_id" ON "execution_spans" ("run_id", "parent_span_id");

CREATE UNIQUE INDEX "ux_spans_root_run" ON "execution_spans" ("run_id") WHERE "kind" = 'Root';

CREATE INDEX "IX_handoffs_from_agent_id" ON "handoffs" ("from_agent_id");

CREATE INDEX "IX_handoffs_to_agent_id" ON "handoffs" ("to_agent_id");

CREATE UNIQUE INDEX "ux_handoffs_pending_task" ON "handoffs" ("task_id") WHERE "state" = 'Pending';

CREATE INDEX "IX_inbox_event_seq" ON "inbox" ("event_seq");

CREATE UNIQUE INDEX "IX_inbox_recipient_agent_id_event_seq" ON "inbox" ("recipient_agent_id", "event_seq");

CREATE INDEX "IX_messages_parent_message_id_created_at_id" ON "messages" ("parent_message_id", "created_at", "id");

CREATE UNIQUE INDEX "IX_messages_project_id_author_principal_id_client_message_id" ON "messages" ("project_id", "author_principal_id", "client_message_id");

CREATE INDEX "IX_messages_project_id_created_at_id" ON "messages" ("project_id", "created_at", "id");

CREATE INDEX "IX_messages_task_id" ON "messages" ("task_id");

CREATE INDEX "IX_projects_team_id" ON "projects" ("team_id");

CREATE UNIQUE INDEX "IX_resource_claims_run_id" ON "resource_claims" ("run_id");

CREATE INDEX "IX_reviews_artifact_id" ON "reviews" ("artifact_id");

CREATE INDEX "IX_reviews_reviewer_agent_id" ON "reviews" ("reviewer_agent_id");

CREATE INDEX "IX_reviews_task_id_artifact_id" ON "reviews" ("task_id", "artifact_id");

CREATE INDEX "IX_runs_agent_id" ON "runs" ("agent_id");

CREATE INDEX "IX_runs_base_artifact_id" ON "runs" ("base_artifact_id");

CREATE INDEX "IX_runs_reporter_connector_id" ON "runs" ("reporter_connector_id");

CREATE UNIQUE INDEX "IX_runs_task_id_attempt_number" ON "runs" ("task_id", "attempt_number");

CREATE UNIQUE INDEX "ux_runs_active_task" ON "runs" ("task_id") WHERE "execution_state" IN ('Accepted', 'Running', 'CancelRequested', 'Unknown');

CREATE INDEX "IX_task_dependencies_depends_on_id" ON "task_dependencies" ("depends_on_id");

CREATE INDEX "IX_task_waits_target_agent_id" ON "task_waits" ("target_agent_id");

CREATE INDEX "IX_task_waits_task_id" ON "task_waits" ("task_id");

CREATE INDEX "IX_tasks_owner_agent_id" ON "tasks" ("owner_agent_id");

CREATE INDEX "IX_tasks_parent_task_id" ON "tasks" ("parent_task_id");

CREATE INDEX "IX_tasks_project_id_state" ON "tasks" ("project_id", "state");

CREATE INDEX "IX_tasks_root_task_id" ON "tasks" ("root_task_id");

CREATE UNIQUE INDEX "IX_telemetry_reports_report_id" ON "telemetry_reports" ("report_id");

CREATE INDEX "IX_usage_groups_owner_span_id" ON "usage_groups" ("owner_span_id");
