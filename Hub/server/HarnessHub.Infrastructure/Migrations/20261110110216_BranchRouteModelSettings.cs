using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class BranchRouteModelSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "history_cleared_after_seq",
                table: "conversation_branches",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddCheckConstraint(
                name: "ck_conversation_branches_history_cleared",
                table: "conversation_branches",
                sql: "history_cleared_after_seq >= 0");

            migrationBuilder.CreateTable(
                name: "branch_route_model_settings",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    revision = table.Column<long>(type: "INTEGER", nullable: false),
                    override_json = table.Column<string>(type: "TEXT", nullable: true),
                    receipt_json = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_branch_route_model_settings", x => new { x.project_id, x.membership_id, x.branch_id });
                    table.CheckConstraint("ck_branch_route_model_settings_revision", "revision >= 0");
                    table.ForeignKey(
                        name: "FK_branch_route_model_settings_conversation_branches_branch_id",
                        column: x => x.branch_id,
                        principalTable: "conversation_branches",
                        principalColumn: "branch_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_branch_route_model_settings_branch_id",
                table: "branch_route_model_settings",
                column: "branch_id");

            migrationBuilder.CreateIndex(
                name: "IX_branch_route_model_settings_connector_id",
                table: "branch_route_model_settings",
                column: "connector_id");

            // Existing conversation-wide selections belong to the member's base native session branch.
            // Its explicit pin survives branch switches; unpinned rows follow the current active branch.
            migrationBuilder.Sql("""
                INSERT INTO branch_route_model_settings
                    (project_id, membership_id, branch_id, connector_id, revision, override_json, receipt_json)
                SELECT member.project_id, member.membership_id,
                       COALESCE(member.session_branch_id, project.active_branch_id),
                       member.participation_connector_id, member.model_route_revision,
                       member.model_override_json, member.model_route_receipt_json
                FROM project_members AS member
                JOIN projects AS project ON project.id = member.project_id
                JOIN conversation_branches AS branch
                  ON branch.branch_id = COALESCE(member.session_branch_id, project.active_branch_id)
                WHERE member.model_route_revision > 0
                  AND member.participation_connector_id IS NOT NULL
                  AND branch.deleted_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "branch_route_model_settings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_conversation_branches_history_cleared",
                table: "conversation_branches");

            migrationBuilder.DropColumn(
                name: "history_cleared_after_seq",
                table: "conversation_branches");
        }
    }
}
