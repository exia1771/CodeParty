using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatActivitySnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "plan_entries_json",
                table: "timeline_activities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "activity_source_confirmed",
                table: "receiver_usage_entries",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "chat_activity_turns",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    source_event_id = table.Column<string>(type: "TEXT", nullable: false),
                    first_started_at = table.Column<string>(type: "TEXT", nullable: true),
                    last_execution_id = table.Column<string>(type: "TEXT", nullable: true),
                    last_execution_started_at = table.Column<string>(type: "TEXT", nullable: true),
                    native_progress_at = table.Column<string>(type: "TEXT", nullable: true),
                    last_outcome = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    last_outcome_at = table.Column<string>(type: "TEXT", nullable: true),
                    observed_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_activity_turns", x => x.id);
                    table.ForeignKey(
                        name: "FK_chat_activity_turns_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_timeline_activities_project_id_branch_id_source_event_id_kind",
                table: "timeline_activities",
                columns: new[] { "project_id", "branch_id", "source_event_id", "kind" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_usage_entries_project_id_branch_id_membership_id_source_event_id",
                table: "receiver_usage_entries",
                columns: new[] { "project_id", "branch_id", "membership_id", "source_event_id" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_activity_turns_project_id_agent_id",
                table: "chat_activity_turns",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_activity_turns_project_id_branch_id_id",
                table: "chat_activity_turns",
                columns: new[] { "project_id", "branch_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_activity_turns_project_id_branch_id_membership_id_id",
                table: "chat_activity_turns",
                columns: new[] { "project_id", "branch_id", "membership_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_activity_turns_project_id_branch_id_membership_id_source_event_id",
                table: "chat_activity_turns",
                columns: new[] { "project_id", "branch_id", "membership_id", "source_event_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chat_activity_turns");

            migrationBuilder.DropIndex(
                name: "IX_timeline_activities_project_id_branch_id_source_event_id_kind",
                table: "timeline_activities");

            migrationBuilder.DropIndex(
                name: "IX_receiver_usage_entries_project_id_branch_id_membership_id_source_event_id",
                table: "receiver_usage_entries");

            migrationBuilder.DropColumn(
                name: "plan_entries_json",
                table: "timeline_activities");

            migrationBuilder.DropColumn(
                name: "activity_source_confirmed",
                table: "receiver_usage_entries");
        }
    }
}
