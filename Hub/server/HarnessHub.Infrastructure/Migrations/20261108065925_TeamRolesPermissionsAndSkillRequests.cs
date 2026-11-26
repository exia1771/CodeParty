using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <summary>
    /// 2026-11-08: team roles carry explicit permissions and no built-in rows remain; the Hub also
    /// queues local Skill add requests and records whether a receiver consumes them. The role data
    /// conversion runs before the old columns are dropped: a customized built-in role becomes a
    /// custom role (so its name / prompt are not lost), a default built-in role's holders become
    /// 无角色, and every friend keeps the explicit permission list it already had.
    /// </summary>
    public partial class TeamRolesPermissionsAndSkillRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_team_roles_built_in",
                table: "team_roles");

            migrationBuilder.AddColumn<string>(
                name: "permissions",
                table: "team_roles",
                type: "TEXT",
                maxLength: 2000,
                nullable: false,
                defaultValue: "[]");

            // Old presets -> explicit lists. Retired task/review keys stay in the stored list so
            // existing behavior and audit data are not silently widened or narrowed by the upgrade.
            migrationBuilder.Sql("""
                UPDATE team_roles SET permissions = CASE permission_preset
                    WHEN 'chat' THEN '["messages.send"]'
                    WHEN 'chat_review' THEN '["messages.send","reviews.submit"]'
                    WHEN 'collaborate' THEN '["messages.send","runs.execute","tasks.create","tasks.delegate","reviews.submit"]'
                    WHEN 'full' THEN '["messages.send","runs.execute","tasks.create","tasks.delegate","tasks.finalize","tasks.control","reviews.submit"]'
                    ELSE '[]'
                END;
                """);

            // A built-in role the user renamed or gave a prompt is preserved as an ordinary custom
            // role. The deterministic key keeps this migration repeatable and stays under 40 chars.
            migrationBuilder.Sql("""
                CREATE TABLE _builtin_role_migration AS
                SELECT team_id,
                       role_key AS old_key,
                       'custom-' || substr(lower(hex(team_id)), 1, 8) || '-' || role_key AS new_key,
                       display_name, prompt, permission_preset, permissions, version, created_at, updated_at
                FROM team_roles
                WHERE built_in = 1
                  AND (prompt <> ''
                       OR (role_key = 'lead' AND display_name <> '委托人')
                       OR (role_key = 'developer' AND display_name <> '开发')
                       OR (role_key = 'reviewer' AND display_name <> '裁定官'));

                UPDATE agents
                SET role = (SELECT m.new_key FROM _builtin_role_migration m
                            WHERE m.team_id = agents.team_id AND m.old_key = agents.role)
                WHERE EXISTS (SELECT 1 FROM _builtin_role_migration m
                              WHERE m.team_id = agents.team_id AND m.old_key = agents.role);

                DELETE FROM team_roles WHERE built_in = 1;

                INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, permissions, built_in, version, created_at, updated_at)
                SELECT team_id, new_key, display_name, prompt, permission_preset, permissions, 0, version, created_at, updated_at
                FROM _builtin_role_migration;

                DROP TABLE _builtin_role_migration;

                -- Everyone else who held an unmodified built-in role is now 无角色. Their
                -- permissions_json is intentionally untouched.
                UPDATE agents SET role = '' WHERE role IN ('lead', 'developer', 'reviewer');
                """);

            migrationBuilder.DropColumn(
                name: "built_in",
                table: "team_roles");

            migrationBuilder.DropColumn(
                name: "permission_preset",
                table: "team_roles");

            migrationBuilder.AddColumn<bool>(
                name: "skill_requests_supported",
                table: "receiver_extension_catalogs",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "receiver_skill_requests",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    path = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    error = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_skill_requests", x => x.id);
                    table.CheckConstraint("ck_receiver_skill_requests_status", "status IN ('pending', 'saved', 'failed', 'unsupported')");
                    table.ForeignKey(
                        name: "FK_receiver_skill_requests_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_skill_requests_connector_id_created_at",
                table: "receiver_skill_requests",
                columns: new[] { "connector_id", "created_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The old preset and built-in rows cannot be reconstructed from explicit lists without
            // inventing policy; this migration is intentionally one-way for role data.
            migrationBuilder.DropTable(
                name: "receiver_skill_requests");

            migrationBuilder.DropColumn(
                name: "skill_requests_supported",
                table: "receiver_extension_catalogs");

            migrationBuilder.DropColumn(
                name: "permissions",
                table: "team_roles");

            migrationBuilder.AddColumn<bool>(
                name: "built_in",
                table: "team_roles",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "permission_preset",
                table: "team_roles",
                type: "TEXT",
                maxLength: 40,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddCheckConstraint(
                name: "ck_team_roles_built_in",
                table: "team_roles",
                sql: "built_in IN (0, 1)");
        }
    }
}
