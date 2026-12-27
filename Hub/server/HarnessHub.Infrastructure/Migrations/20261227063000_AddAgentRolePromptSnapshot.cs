using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <summary>
    /// Copies assigned role prompts onto agents so role templates can be edited or deleted freely
    /// while existing friends keep the prompt snapshot captured when the role was assigned.
    /// </summary>
    public partial class AddAgentRolePromptSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "role_display_name",
                table: "agents",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "role_prompt",
                table: "agents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "role_version",
                table: "agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("""
                UPDATE agents
                SET
                    role_prompt = COALESCE((
                        SELECT tr.prompt
                        FROM team_roles AS tr
                        WHERE tr.team_id = agents.team_id AND tr.role_key = agents.role
                    ), ''),
                    role_display_name = (
                        SELECT tr.display_name
                        FROM team_roles AS tr
                        WHERE tr.team_id = agents.team_id AND tr.role_key = agents.role
                    ),
                    role_version = COALESCE((
                        SELECT tr.version
                        FROM team_roles AS tr
                        WHERE tr.team_id = agents.team_id AND tr.role_key = agents.role
                    ), 0)
                WHERE agents.role <> '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "role_display_name",
                table: "agents");

            migrationBuilder.DropColumn(
                name: "role_prompt",
                table: "agents");

            migrationBuilder.DropColumn(
                name: "role_version",
                table: "agents");
        }
    }
}
