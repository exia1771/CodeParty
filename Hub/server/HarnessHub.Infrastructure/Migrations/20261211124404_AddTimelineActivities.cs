using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTimelineActivities : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "timeline_activities",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    activity_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    subtype = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    summary = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    started_at = table.Column<string>(type: "TEXT", nullable: false),
                    ended_at = table.Column<string>(type: "TEXT", nullable: true),
                    observed_at = table.Column<string>(type: "TEXT", nullable: false),
                    duration_ms = table.Column<long>(type: "INTEGER", nullable: true),
                    time_source = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    session_task_id = table.Column<string>(type: "TEXT", nullable: true),
                    plan_entry_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    turn_key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    steps_total = table.Column<int>(type: "INTEGER", nullable: true),
                    steps_completed = table.Column<int>(type: "INTEGER", nullable: true),
                    steps_in_progress = table.Column<int>(type: "INTEGER", nullable: true),
                    plan_updated_at = table.Column<string>(type: "TEXT", nullable: true),
                    first_observed_event_seq = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_timeline_activities", x => x.id);
                    table.ForeignKey(
                        name: "FK_timeline_activities_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_timeline_activities_project_id_agent_id",
                table: "timeline_activities",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_timeline_activities_project_id_branch_id_id",
                table: "timeline_activities",
                columns: new[] { "project_id", "branch_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_timeline_activities_project_id_membership_id_branch_id_activity_id_id",
                table: "timeline_activities",
                columns: new[] { "project_id", "membership_id", "branch_id", "activity_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_timeline_activities_project_id_membership_id_branch_id_id",
                table: "timeline_activities",
                columns: new[] { "project_id", "membership_id", "branch_id", "id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "timeline_activities");
        }
    }
}
