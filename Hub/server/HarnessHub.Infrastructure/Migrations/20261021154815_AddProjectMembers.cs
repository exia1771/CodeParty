using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "project_members",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    joined_at = table.Column<string>(type: "TEXT", nullable: false),
                    added_by_principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_members", x => new { x.project_id, x.agent_id });
                    table.ForeignKey(
                        name: "FK_project_members_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_project_members_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_project_members_agent_id",
                table: "project_members",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_project_members_project_id",
                table: "project_members",
                column: "project_id");

            // Preserve pre-membership behavior for existing groups: every non-archived
            // teammate is a member. New groups opt in explicitly.
            migrationBuilder.Sql(
                """
                INSERT INTO "project_members" ("project_id", "agent_id", "joined_at", "added_by_principal_id")
                SELECT p."id", a."id", strftime('%Y-%m-%dT%H:%M:%fZ', 'now'), 'migration'
                FROM "projects" AS p
                JOIN "agents" AS a ON a."team_id" = p."team_id"
                WHERE a."archived" = 0;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "project_members");
        }
    }
}
