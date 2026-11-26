using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTeamRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "team_roles",
                columns: table => new
                {
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    role_key = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    prompt = table.Column<string>(type: "TEXT", nullable: false),
                    permission_preset = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    built_in = table.Column<bool>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_team_roles", x => new { x.team_id, x.role_key });
                    table.CheckConstraint("ck_team_roles_built_in", "built_in IN (0, 1)");
                    table.CheckConstraint("ck_team_roles_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_team_roles_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_team_roles_team_id_display_name",
                table: "team_roles",
                columns: new[] { "team_id", "display_name" },
                unique: true);

            // Every existing team gets the three built-in roles with the names the desktop
            // already showed, an empty prompt and the preset its role defaults always had.
            // Agents keep their role keys, so their permissions do not change.
            migrationBuilder.Sql(
                """
                INSERT INTO team_roles (team_id, role_key, display_name, prompt, permission_preset, built_in, version, created_at, updated_at)
                SELECT id, 'lead', '委托人', '', 'full', 1, 1, created_at, created_at FROM teams
                UNION ALL
                SELECT id, 'developer', '开发', '', 'collaborate', 1, 1, created_at, created_at FROM teams
                UNION ALL
                SELECT id, 'reviewer', '裁定官', '', 'chat_review', 1, 1, created_at, created_at FROM teams;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "team_roles");
        }
    }
}
