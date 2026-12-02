using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMemberConnectorWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "member_connector_workspaces",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_key = table.Column<string>(type: "TEXT", nullable: false),
                    workspace_path = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_member_connector_workspaces", x => new { x.project_id, x.membership_id, x.connector_id, x.branch_key });
                    table.ForeignKey(
                        name: "FK_member_connector_workspaces_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_member_connector_workspaces_connector_id",
                table: "member_connector_workspaces",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_member_connector_workspaces_project_id_membership_id",
                table: "member_connector_workspaces",
                columns: new[] { "project_id", "membership_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "member_connector_workspaces");
        }
    }
}
