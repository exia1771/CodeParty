using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBranchPermissionPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "default_permission_mode",
                table: "conversation_branches",
                type: "TEXT",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "permission_settings_version",
                table: "conversation_branches",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "branch_permission_overrides",
                columns: table => new
                {
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    permission_mode = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_branch_permission_overrides", x => new { x.branch_id, x.membership_id });
                    table.CheckConstraint("ck_branch_permission_overrides_mode", "permission_mode IN ('workspace_write','full_access')");
                    table.ForeignKey(
                        name: "FK_branch_permission_overrides_conversation_branches_branch_id",
                        column: x => x.branch_id,
                        principalTable: "conversation_branches",
                        principalColumn: "branch_id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_branch_permission_overrides_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_branch_permission_overrides_project_id",
                table: "branch_permission_overrides",
                column: "project_id");

            // Every non-null pre-policy route mode came from an explicit desktop
            // selection. Preserve it as an override, including closed sessions.
            migrationBuilder.Sql("""
                INSERT OR IGNORE INTO branch_permission_overrides (branch_id, membership_id, project_id, permission_mode)
                SELECT COALESCE(m.session_branch_id, p.active_branch_id), m.membership_id, m.project_id, m.permission_mode
                FROM project_members AS m JOIN projects AS p ON p.id = m.project_id
                WHERE m.permission_mode IS NOT NULL;
                INSERT OR IGNORE INTO branch_permission_overrides (branch_id, membership_id, project_id, permission_mode)
                SELECT branch_id, membership_id, project_id, permission_mode FROM branch_sessions
                WHERE permission_mode IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "branch_permission_overrides");

            migrationBuilder.DropColumn(
                name: "default_permission_mode",
                table: "conversation_branches");

            migrationBuilder.DropColumn(
                name: "permission_settings_version",
                table: "conversation_branches");
        }
    }
}
