using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddKeyVault : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "key_vault_entries",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    secret_version = table.Column<int>(type: "INTEGER", nullable: false),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    account_label = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    owner_kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    owner_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    created_by_principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    created_by_connector_id = table.Column<string>(type: "TEXT", nullable: true),
                    created_in_project_id = table.Column<string>(type: "TEXT", nullable: true),
                    created_in_branch_id = table.Column<string>(type: "TEXT", nullable: true),
                    description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    allowed_purposes_json = table.Column<string>(type: "TEXT", nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    has_token = table.Column<bool>(type: "INTEGER", nullable: false),
                    has_api_key = table.Column<bool>(type: "INTEGER", nullable: false),
                    has_username = table.Column<bool>(type: "INTEGER", nullable: false),
                    has_password = table.Column<bool>(type: "INTEGER", nullable: false),
                    secret_hint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    secret_health = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false),
                    rotated_at = table.Column<string>(type: "TEXT", nullable: true),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true),
                    deleted_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_key_vault_entries", x => x.id);
                    table.CheckConstraint("ck_key_vault_entries_health", "secret_health IN ('ok', 'missing', 'unreadable')");
                    table.CheckConstraint("ck_key_vault_entries_kind", "kind IN ('token', 'api_key', 'username_password')");
                    table.CheckConstraint("ck_key_vault_entries_owner", "owner_kind IN ('user', 'agent')");
                    table.CheckConstraint("ck_key_vault_entries_status", "status IN ('pending_approval', 'active', 'revoked')");
                    table.CheckConstraint("ck_key_vault_entries_versions", "version >= 1 AND secret_version >= 1");
                    table.ForeignKey(
                        name: "FK_key_vault_entries_agents_owner_agent_id",
                        column: x => x.owner_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_entries_connectors_created_by_connector_id",
                        column: x => x.created_by_connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_entries_projects_created_in_project_id",
                        column: x => x.created_in_project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "key_vault_audit_logs",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_display_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    grant_id = table.Column<string>(type: "TEXT", nullable: true),
                    usage_id = table.Column<string>(type: "TEXT", nullable: true),
                    action = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    actor_kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    actor_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    actor_display_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    target_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    target_display_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    project_id = table.Column<string>(type: "TEXT", nullable: true),
                    branch_id = table.Column<string>(type: "TEXT", nullable: true),
                    purpose_snapshot = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    fixed_summary = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    sanitized_note = table.Column<string>(type: "TEXT", maxLength: 240, nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    occurred_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_key_vault_audit_logs", x => x.id);
                    table.CheckConstraint("ck_key_vault_audit_actor_kind", "actor_kind IN ('user', 'agent', 'system')");
                    table.ForeignKey(
                        name: "FK_key_vault_audit_logs_key_vault_entries_entry_id",
                        column: x => x.entry_id,
                        principalTable: "key_vault_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "key_vault_grants",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_id = table.Column<string>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    scope_kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: true),
                    branch_id = table.Column<string>(type: "TEXT", nullable: true),
                    allowed_purposes_json = table.Column<string>(type: "TEXT", nullable: false),
                    consumer_key = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    note = table.Column<string>(type: "TEXT", maxLength: 240, nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    expires_at = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_key_vault_grants", x => x.id);
                    table.CheckConstraint("ck_key_vault_grants_scope", "scope_kind IN ('any_authorized_session', 'project', 'branch')");
                    table.CheckConstraint("ck_key_vault_grants_status", "status IN ('active', 'revoked')");
                    table.CheckConstraint("ck_key_vault_grants_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_key_vault_grants_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_grants_key_vault_entries_entry_id",
                        column: x => x.entry_id,
                        principalTable: "key_vault_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_grants_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "key_vault_secrets",
                columns: table => new
                {
                    entry_id = table.Column<string>(type: "TEXT", nullable: false),
                    field_key = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    secret_version = table.Column<int>(type: "INTEGER", nullable: false),
                    ciphertext = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_key_vault_secrets", x => new { x.entry_id, x.field_key });
                    table.CheckConstraint("ck_key_vault_secrets_field", "field_key IN ('token', 'api_key', 'username', 'password')");
                    table.CheckConstraint("ck_key_vault_secrets_version", "secret_version >= 1");
                    table.ForeignKey(
                        name: "FK_key_vault_secrets_key_vault_entries_entry_id",
                        column: x => x.entry_id,
                        principalTable: "key_vault_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "key_vault_usage_logs",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_display_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    credential_kind_snapshot = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    grant_id = table.Column<string>(type: "TEXT", nullable: true),
                    secret_version = table.Column<int>(type: "INTEGER", nullable: false),
                    consumer_key = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    agent_display_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    membership_id = table.Column<string>(type: "TEXT", nullable: true),
                    connector_id = table.Column<string>(type: "TEXT", nullable: true),
                    project_id = table.Column<string>(type: "TEXT", nullable: true),
                    project_name_snapshot = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    branch_id = table.Column<string>(type: "TEXT", nullable: true),
                    native_session_ref = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    purpose = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    sanitized_note = table.Column<string>(type: "TEXT", maxLength: 240, nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    outcome_code = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    started_at = table.Column<string>(type: "TEXT", nullable: false),
                    completed_at = table.Column<string>(type: "TEXT", nullable: true),
                    expires_at = table.Column<string>(type: "TEXT", nullable: true),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_key_vault_usage_logs", x => x.id);
                    table.CheckConstraint("ck_key_vault_usage_kind", "credential_kind_snapshot IN ('token', 'api_key', 'username_password')");
                    table.CheckConstraint("ck_key_vault_usage_secret_version", "secret_version >= 0");
                    table.CheckConstraint("ck_key_vault_usage_status", "status IN ('in_use', 'succeeded', 'failed', 'revoked', 'expired', 'denied')");
                    table.ForeignKey(
                        name: "FK_key_vault_usage_logs_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_usage_logs_key_vault_entries_entry_id",
                        column: x => x.entry_id,
                        principalTable: "key_vault_entries",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_key_vault_usage_logs_key_vault_grants_grant_id",
                        column: x => x.grant_id,
                        principalTable: "key_vault_grants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_audit_logs_entry_id_occurred_at",
                table: "key_vault_audit_logs",
                columns: new[] { "entry_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_audit_logs_occurred_at",
                table: "key_vault_audit_logs",
                column: "occurred_at");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_created_by_connector_id",
                table: "key_vault_entries",
                column: "created_by_connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_created_in_project_id",
                table: "key_vault_entries",
                column: "created_in_project_id");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_deleted_at_updated_at",
                table: "key_vault_entries",
                columns: new[] { "deleted_at", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_owner_agent_id",
                table: "key_vault_entries",
                column: "owner_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_grants_agent_id_status",
                table: "key_vault_grants",
                columns: new[] { "agent_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_grants_entry_id_agent_id",
                table: "key_vault_grants",
                columns: new[] { "entry_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_grants_project_id",
                table: "key_vault_grants",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_agent_id_started_at",
                table: "key_vault_usage_logs",
                columns: new[] { "agent_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_entry_id_started_at",
                table: "key_vault_usage_logs",
                columns: new[] { "entry_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_grant_id",
                table: "key_vault_usage_logs",
                column: "grant_id");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_started_at",
                table: "key_vault_usage_logs",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_status_started_at",
                table: "key_vault_usage_logs",
                columns: new[] { "status", "started_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "key_vault_audit_logs");

            migrationBuilder.DropTable(
                name: "key_vault_secrets");

            migrationBuilder.DropTable(
                name: "key_vault_usage_logs");

            migrationBuilder.DropTable(
                name: "key_vault_grants");

            migrationBuilder.DropTable(
                name: "key_vault_entries");
        }
    }
}
