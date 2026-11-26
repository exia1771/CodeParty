using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDecisionApi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "decision_presets",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    normalized_name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    rules_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decision_presets", x => x.id);
                    table.CheckConstraint("ck_decision_preset_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_decision_presets_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "decision_project_rules",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    rules_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decision_project_rules", x => x.project_id);
                    table.CheckConstraint("ck_decision_project_rules_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_decision_project_rules_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "decision_providers",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    type_key = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    values_json = table.Column<string>(type: "TEXT", nullable: false),
                    secrets_json = table.Column<string>(type: "TEXT", nullable: false),
                    proxy_mode = table.Column<string>(type: "TEXT", maxLength: 12, nullable: false),
                    timeout_ms = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decision_providers", x => x.id);
                    table.CheckConstraint("ck_decision_provider_proxy", "proxy_mode IN ('inherit','direct')");
                    table.CheckConstraint("ck_decision_provider_timeout", "timeout_ms BETWEEN 1000 AND 60000");
                });

            migrationBuilder.CreateTable(
                name: "decision_tenant_settings",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    catalog_version = table.Column<int>(type: "INTEGER", nullable: false),
                    active_provider_id = table.Column<string>(type: "TEXT", nullable: true),
                    proxy_version = table.Column<int>(type: "INTEGER", nullable: false),
                    proxy_mode = table.Column<string>(type: "TEXT", maxLength: 12, nullable: false),
                    proxy_address = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decision_tenant_settings", x => x.id);
                    table.CheckConstraint("ck_decision_settings_proxy", "proxy_mode IN ('direct','http')");
                    table.CheckConstraint("ck_decision_settings_singleton", "id = 1");
                    table.CheckConstraint("ck_decision_settings_versions", "catalog_version >= 0 AND proxy_version >= 0");
                    table.ForeignKey(
                        name: "FK_decision_tenant_settings_decision_providers_active_provider_id",
                        column: x => x.active_provider_id,
                        principalTable: "decision_providers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_decision_presets_team_id_normalized_name",
                table: "decision_presets",
                columns: new[] { "team_id", "normalized_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_decision_tenant_settings_active_provider_id",
                table: "decision_tenant_settings",
                column: "active_provider_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "decision_presets");

            migrationBuilder.DropTable(
                name: "decision_project_rules");

            migrationBuilder.DropTable(
                name: "decision_tenant_settings");

            migrationBuilder.DropTable(
                name: "decision_providers");
        }
    }
}
