using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "session_tasks",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    origin = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    summary = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    scope_json = table.Column<string>(type: "TEXT", nullable: false),
                    plan_json = table.Column<string>(type: "TEXT", nullable: true),
                    started_at = table.Column<string>(type: "TEXT", nullable: false),
                    ended_at = table.Column<string>(type: "TEXT", nullable: true),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_session_tasks", x => x.id);
                    table.CheckConstraint("ck_session_tasks_status", "status IN ('active','completed','abandoned','replaced','interrupted')");
                    table.ForeignKey(
                        name: "FK_session_tasks_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_session_tasks_agent_id",
                table: "session_tasks",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_session_tasks_project_id_agent_id",
                table: "session_tasks",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_session_tasks_project_id_branch_id_started_at",
                table: "session_tasks",
                columns: new[] { "project_id", "branch_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_session_tasks_task_id",
                table: "session_tasks",
                column: "task_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_session_tasks_active",
                table: "session_tasks",
                columns: new[] { "project_id", "membership_id", "branch_id" },
                unique: true,
                filter: "status = 'active'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "session_tasks");
        }
    }
}
