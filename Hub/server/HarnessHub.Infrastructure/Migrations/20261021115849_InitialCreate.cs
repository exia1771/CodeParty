using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "commands",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    operation = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    idempotency_key = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    request_hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    response_json = table.Column<string>(type: "TEXT", nullable: false),
                    event_cursor = table.Column<long>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_commands", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "teams",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_teams", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "agents",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    role = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    responsibilities = table.Column<string>(type: "TEXT", nullable: false),
                    avatar_ref = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    permissions_json = table.Column<string>(type: "TEXT", nullable: false),
                    archived = table.Column<bool>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agents", x => x.id);
                    table.CheckConstraint("ck_agents_archived", "archived IN (0, 1)");
                    table.CheckConstraint("ck_agents_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_agents_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "projects",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    repository = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    default_branch = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    dispatch_paused = table.Column<bool>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_projects", x => x.id);
                    table.CheckConstraint("ck_projects_dispatch_paused", "dispatch_paused IN (0, 1)");
                    table.CheckConstraint("ck_projects_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_projects_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "connectors",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_allowlist_json = table.Column<string>(type: "TEXT", nullable: false),
                    entry_type = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    capabilities_json = table.Column<string>(type: "TEXT", nullable: false),
                    harness_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    harness_version = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    last_seen_at = table.Column<string>(type: "TEXT", nullable: true),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_connectors", x => x.id);
                    table.ForeignKey(
                        name: "FK_connectors_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "events",
                columns: table => new
                {
                    seq = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    event_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    type = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    entity_id = table.Column<string>(type: "TEXT", nullable: false),
                    entity_version = table.Column<int>(type: "INTEGER", nullable: true),
                    payload_json = table.Column<string>(type: "TEXT", nullable: false),
                    caused_by_command_id = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_events", x => x.seq);
                    table.ForeignKey(
                        name: "FK_events_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tasks",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    parent_task_id = table.Column<string>(type: "TEXT", nullable: true),
                    root_task_id = table.Column<string>(type: "TEXT", nullable: false),
                    title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "TEXT", nullable: false),
                    acceptance_json = table.Column<string>(type: "TEXT", nullable: false),
                    owner_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    state = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    blocking_reason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    current_artifact_id = table.Column<string>(type: "TEXT", nullable: true),
                    required_checks_json = table.Column<string>(type: "TEXT", nullable: false),
                    created_by = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_tasks", x => x.id);
                    table.CheckConstraint("ck_tasks_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_tasks_agents_owner_agent_id",
                        column: x => x.owner_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tasks_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tasks_tasks_parent_task_id",
                        column: x => x.parent_task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_tasks_tasks_root_task_id",
                        column: x => x.root_task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "access_tokens",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    token_digest = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    expires_at = table.Column<string>(type: "TEXT", nullable: true),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_access_tokens", x => x.id);
                    table.ForeignKey(
                        name: "FK_access_tokens_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "inbox",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    recipient_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    event_seq = table.Column<long>(type: "INTEGER", nullable: false),
                    acknowledged_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbox", x => x.id);
                    table.ForeignKey(
                        name: "FK_inbox_agents_recipient_agent_id",
                        column: x => x.recipient_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_inbox_events_event_seq",
                        column: x => x.event_seq,
                        principalTable: "events",
                        principalColumn: "seq",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "handoffs",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    from_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    to_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    context_json = table.Column<string>(type: "TEXT", nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    resolved_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_handoffs", x => x.id);
                    table.CheckConstraint("ck_handoffs_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_handoffs_agents_from_agent_id",
                        column: x => x.from_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_handoffs_agents_to_agent_id",
                        column: x => x.to_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_handoffs_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "messages",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    author_principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    author_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    parent_message_id = table.Column<string>(type: "TEXT", nullable: true),
                    task_id = table.Column<string>(type: "TEXT", nullable: true),
                    kind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    body = table.Column<string>(type: "TEXT", nullable: false),
                    mentions_json = table.Column<string>(type: "TEXT", nullable: false),
                    client_message_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_messages", x => x.id);
                    table.ForeignKey(
                        name: "FK_messages_messages_parent_message_id",
                        column: x => x.parent_message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_messages_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "task_dependencies",
                columns: table => new
                {
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    depends_on_id = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_dependencies", x => new { x.task_id, x.depends_on_id });
                    table.ForeignKey(
                        name: "FK_task_dependencies_tasks_depends_on_id",
                        column: x => x.depends_on_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_dependencies_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "task_waits",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    question = table.Column<string>(type: "TEXT", nullable: false),
                    target_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    answer = table.Column<string>(type: "TEXT", nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    answered_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_waits", x => x.id);
                    table.ForeignKey(
                        name: "FK_task_waits_agents_target_agent_id",
                        column: x => x.target_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_waits_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "artifacts",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    run_id = table.Column<string>(type: "TEXT", nullable: false),
                    revision_digest = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    base_revision = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    repository = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    location = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    evidence_json = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_artifacts", x => x.id);
                    table.ForeignKey(
                        name: "FK_artifacts_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "reviews",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    artifact_id = table.Column<string>(type: "TEXT", nullable: false),
                    reviewer_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    verdict = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    findings_json = table.Column<string>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    submitted_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_reviews", x => x.id);
                    table.CheckConstraint("ck_reviews_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_reviews_agents_reviewer_agent_id",
                        column: x => x.reviewer_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reviews_artifacts_artifact_id",
                        column: x => x.artifact_id,
                        principalTable: "artifacts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_reviews_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "runs",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    reporter_connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    attempt_number = table.Column<int>(type: "INTEGER", nullable: false),
                    execution_state = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    external_reference = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    resource_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    base_artifact_id = table.Column<string>(type: "TEXT", nullable: true),
                    confirmation_source = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                    started_at = table.Column<string>(type: "TEXT", nullable: true),
                    ended_at = table.Column<string>(type: "TEXT", nullable: true),
                    public_summary = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_runs", x => x.id);
                    table.CheckConstraint("ck_runs_attempt", "attempt_number >= 1");
                    table.ForeignKey(
                        name: "FK_runs_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_artifacts_base_artifact_id",
                        column: x => x.base_artifact_id,
                        principalTable: "artifacts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_connectors_reporter_connector_id",
                        column: x => x.reporter_connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_runs_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "execution_spans",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    run_id = table.Column<string>(type: "TEXT", nullable: false),
                    parent_span_id = table.Column<string>(type: "TEXT", nullable: true),
                    kind = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    label = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    external_reference = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    latest_seq = table.Column<long>(type: "INTEGER", nullable: false),
                    latest_report_json = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_execution_spans", x => x.id);
                    table.CheckConstraint("ck_spans_latest_seq", "latest_seq >= 0");
                    table.ForeignKey(
                        name: "FK_execution_spans_execution_spans_parent_span_id",
                        column: x => x.parent_span_id,
                        principalTable: "execution_spans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_execution_spans_runs_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "resource_claims",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    resource_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    run_id = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resource_claims", x => new { x.project_id, x.resource_id });
                    table.ForeignKey(
                        name: "FK_resource_claims_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_resource_claims_runs_run_id",
                        column: x => x.run_id,
                        principalTable: "runs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "telemetry_reports",
                columns: table => new
                {
                    span_id = table.Column<string>(type: "TEXT", nullable: false),
                    seq = table.Column<long>(type: "INTEGER", nullable: false),
                    report_id = table.Column<string>(type: "TEXT", nullable: false),
                    canonical_hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    report_json = table.Column<string>(type: "TEXT", nullable: false),
                    received_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_telemetry_reports", x => new { x.span_id, x.seq });
                    table.CheckConstraint("ck_telemetry_seq", "seq >= 1");
                    table.ForeignKey(
                        name: "FK_telemetry_reports_execution_spans_span_id",
                        column: x => x.span_id,
                        principalTable: "execution_spans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "usage_groups",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    usage_group_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    owner_span_id = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_usage_groups", x => new { x.project_id, x.usage_group_id });
                    table.ForeignKey(
                        name: "FK_usage_groups_execution_spans_owner_span_id",
                        column: x => x.owner_span_id,
                        principalTable: "execution_spans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_usage_groups_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_access_tokens_connector_id",
                table: "access_tokens",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_access_tokens_token_digest",
                table: "access_tokens",
                column: "token_digest",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agents_team_id",
                table: "agents",
                column: "team_id");

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_run_id",
                table: "artifacts",
                column: "run_id");

            migrationBuilder.CreateIndex(
                name: "IX_artifacts_task_id",
                table: "artifacts",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_commands_principal_id_idempotency_key",
                table: "commands",
                columns: new[] { "principal_id", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_connectors_agent_id",
                table: "connectors",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_events_event_id",
                table: "events",
                column: "event_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_events_project_id_seq",
                table: "events",
                columns: new[] { "project_id", "seq" });

            migrationBuilder.CreateIndex(
                name: "IX_execution_spans_parent_span_id",
                table: "execution_spans",
                column: "parent_span_id");

            migrationBuilder.CreateIndex(
                name: "IX_execution_spans_run_id_parent_span_id",
                table: "execution_spans",
                columns: new[] { "run_id", "parent_span_id" });

            migrationBuilder.CreateIndex(
                name: "ux_spans_root_run",
                table: "execution_spans",
                column: "run_id",
                unique: true,
                filter: "\"kind\" = 'Root'");

            migrationBuilder.CreateIndex(
                name: "IX_handoffs_from_agent_id",
                table: "handoffs",
                column: "from_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_handoffs_to_agent_id",
                table: "handoffs",
                column: "to_agent_id");

            migrationBuilder.CreateIndex(
                name: "ux_handoffs_pending_task",
                table: "handoffs",
                column: "task_id",
                unique: true,
                filter: "\"state\" = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_inbox_event_seq",
                table: "inbox",
                column: "event_seq");

            migrationBuilder.CreateIndex(
                name: "IX_inbox_recipient_agent_id_event_seq",
                table: "inbox",
                columns: new[] { "recipient_agent_id", "event_seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_parent_message_id_created_at_id",
                table: "messages",
                columns: new[] { "parent_message_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_messages_project_id_author_principal_id_client_message_id",
                table: "messages",
                columns: new[] { "project_id", "author_principal_id", "client_message_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_project_id_created_at_id",
                table: "messages",
                columns: new[] { "project_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_messages_task_id",
                table: "messages",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_projects_team_id",
                table: "projects",
                column: "team_id");

            migrationBuilder.CreateIndex(
                name: "IX_resource_claims_run_id",
                table: "resource_claims",
                column: "run_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_reviews_artifact_id",
                table: "reviews",
                column: "artifact_id");

            migrationBuilder.CreateIndex(
                name: "IX_reviews_reviewer_agent_id",
                table: "reviews",
                column: "reviewer_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_reviews_task_id_artifact_id",
                table: "reviews",
                columns: new[] { "task_id", "artifact_id" });

            migrationBuilder.CreateIndex(
                name: "IX_runs_agent_id",
                table: "runs",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_runs_base_artifact_id",
                table: "runs",
                column: "base_artifact_id");

            migrationBuilder.CreateIndex(
                name: "IX_runs_reporter_connector_id",
                table: "runs",
                column: "reporter_connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_runs_task_id_attempt_number",
                table: "runs",
                columns: new[] { "task_id", "attempt_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_runs_active_task",
                table: "runs",
                column: "task_id",
                unique: true,
                filter: "\"execution_state\" IN ('Accepted', 'Running', 'CancelRequested', 'Unknown')");

            migrationBuilder.CreateIndex(
                name: "IX_task_dependencies_depends_on_id",
                table: "task_dependencies",
                column: "depends_on_id");

            migrationBuilder.CreateIndex(
                name: "IX_task_waits_target_agent_id",
                table: "task_waits",
                column: "target_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_task_waits_task_id",
                table: "task_waits",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_tasks_owner_agent_id",
                table: "tasks",
                column: "owner_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_tasks_parent_task_id",
                table: "tasks",
                column: "parent_task_id");

            migrationBuilder.CreateIndex(
                name: "IX_tasks_project_id_state",
                table: "tasks",
                columns: new[] { "project_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_tasks_root_task_id",
                table: "tasks",
                column: "root_task_id");

            migrationBuilder.CreateIndex(
                name: "IX_telemetry_reports_report_id",
                table: "telemetry_reports",
                column: "report_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_usage_groups_owner_span_id",
                table: "usage_groups",
                column: "owner_span_id");

            migrationBuilder.AddForeignKey(
                name: "FK_artifacts_runs_run_id",
                table: "artifacts",
                column: "run_id",
                principalTable: "runs",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_runs_connectors_reporter_connector_id",
                table: "runs");

            migrationBuilder.DropForeignKey(
                name: "FK_agents_teams_team_id",
                table: "agents");

            migrationBuilder.DropForeignKey(
                name: "FK_projects_teams_team_id",
                table: "projects");

            migrationBuilder.DropForeignKey(
                name: "FK_artifacts_runs_run_id",
                table: "artifacts");

            migrationBuilder.DropTable(
                name: "access_tokens");

            migrationBuilder.DropTable(
                name: "commands");

            migrationBuilder.DropTable(
                name: "handoffs");

            migrationBuilder.DropTable(
                name: "inbox");

            migrationBuilder.DropTable(
                name: "messages");

            migrationBuilder.DropTable(
                name: "resource_claims");

            migrationBuilder.DropTable(
                name: "reviews");

            migrationBuilder.DropTable(
                name: "task_dependencies");

            migrationBuilder.DropTable(
                name: "task_waits");

            migrationBuilder.DropTable(
                name: "telemetry_reports");

            migrationBuilder.DropTable(
                name: "usage_groups");

            migrationBuilder.DropTable(
                name: "events");

            migrationBuilder.DropTable(
                name: "execution_spans");

            migrationBuilder.DropTable(
                name: "connectors");

            migrationBuilder.DropTable(
                name: "teams");

            migrationBuilder.DropTable(
                name: "runs");

            migrationBuilder.DropTable(
                name: "artifacts");

            migrationBuilder.DropTable(
                name: "tasks");

            migrationBuilder.DropTable(
                name: "agents");

            migrationBuilder.DropTable(
                name: "projects");
        }
    }
}
