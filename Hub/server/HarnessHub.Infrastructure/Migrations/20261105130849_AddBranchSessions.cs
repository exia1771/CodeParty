using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBranchSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "branch_id",
                table: "receiver_turn_stops",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "idle_close_minutes",
                table: "projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<string>(
                name: "session_activity_at",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "session_close_reason",
                table: "project_members",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "session_closed_at",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "branch_id",
                table: "inbox",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "branch_sessions",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    session_generation = table.Column<long>(type: "INTEGER", nullable: false),
                    session_request_id = table.Column<string>(type: "TEXT", nullable: true),
                    requested_workspace = table.Column<string>(type: "TEXT", nullable: true),
                    history_after_event_seq = table.Column<long>(type: "INTEGER", nullable: false),
                    workspace_receipt_json = table.Column<string>(type: "TEXT", nullable: true),
                    session_mode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    opened_at = table.Column<string>(type: "TEXT", nullable: false),
                    session_closed_at = table.Column<string>(type: "TEXT", nullable: true),
                    session_close_reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    session_activity_at = table.Column<string>(type: "TEXT", nullable: true),
                    report_json = table.Column<string>(type: "TEXT", nullable: true),
                    report_instance_id = table.Column<string>(type: "TEXT", nullable: true),
                    reported_at = table.Column<string>(type: "TEXT", nullable: true),
                    runtime_json = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_branch_sessions", x => x.id);
                    table.CheckConstraint("ck_branch_sessions_generation", "session_generation >= 0");
                    table.ForeignKey(
                        name: "FK_branch_sessions_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_branch_sessions_agent_id",
                table: "branch_sessions",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_branch_sessions_connector_id",
                table: "branch_sessions",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_branch_sessions_project_id_agent_id",
                table: "branch_sessions",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_branch_sessions_project_id_branch_id",
                table: "branch_sessions",
                columns: new[] { "project_id", "branch_id" });

            migrationBuilder.CreateIndex(
                name: "IX_branch_sessions_project_id_membership_id_branch_id",
                table: "branch_sessions",
                columns: new[] { "project_id", "membership_id", "branch_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "branch_sessions");

            migrationBuilder.DropColumn(
                name: "branch_id",
                table: "receiver_turn_stops");

            migrationBuilder.DropColumn(
                name: "idle_close_minutes",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "session_activity_at",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_close_reason",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_closed_at",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "branch_id",
                table: "inbox");
        }
    }
}
