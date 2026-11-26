using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverBackgroundTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_background_tasks",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    task_id = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    generation = table.Column<long>(type: "INTEGER", nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    started_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false),
                    received_at = table.Column<string>(type: "TEXT", nullable: false),
                    task_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_background_tasks", x => x.id);
                    table.CheckConstraint("ck_receiver_background_tasks_generation", "generation >= 0");
                    table.ForeignKey(
                        name: "FK_receiver_background_tasks_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_background_tasks_agent_id",
                table: "receiver_background_tasks",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_background_tasks_project_id_agent_id",
                table: "receiver_background_tasks",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_background_tasks_project_id_branch_id",
                table: "receiver_background_tasks",
                columns: new[] { "project_id", "branch_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_background_tasks_project_id_membership_id_branch_id_session_key_task_id",
                table: "receiver_background_tasks",
                columns: new[] { "project_id", "membership_id", "branch_id", "session_key", "task_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_background_tasks");
        }
    }
}
