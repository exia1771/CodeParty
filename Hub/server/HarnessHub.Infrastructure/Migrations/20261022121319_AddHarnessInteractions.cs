using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddHarnessInteractions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "interaction_id",
                table: "messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "interactions",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    message_id = table.Column<string>(type: "TEXT", nullable: false),
                    requester_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    requester_connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    body = table.Column<string>(type: "TEXT", nullable: true),
                    options_json = table.Column<string>(type: "TEXT", nullable: false),
                    min_selections = table.Column<int>(type: "INTEGER", nullable: true),
                    max_selections = table.Column<int>(type: "INTEGER", nullable: true),
                    allow_text = table.Column<bool>(type: "INTEGER", nullable: false),
                    action_json = table.Column<string>(type: "TEXT", nullable: true),
                    native_ref = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: true),
                    run_id = table.Column<string>(type: "TEXT", nullable: true),
                    state = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    close_reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    close_detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    expires_at = table.Column<string>(type: "TEXT", nullable: false),
                    closed_at = table.Column<string>(type: "TEXT", nullable: true),
                    response_decision = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    response_option_ids_json = table.Column<string>(type: "TEXT", nullable: false),
                    response_text = table.Column<string>(type: "TEXT", nullable: true),
                    answered_by = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    answered_at = table.Column<string>(type: "TEXT", nullable: true),
                    delivery_state = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    delivery_detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    delivery_updated_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_interactions", x => x.id);
                    table.CheckConstraint("ck_interactions_state", "state IN ('pending', 'answered', 'closed')");
                    table.CheckConstraint("ck_interactions_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_interactions_messages_message_id",
                        column: x => x.message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_interactions_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_interactions_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_interactions_message_id",
                table: "interactions",
                column: "message_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_interactions_project_id_created_at_id",
                table: "interactions",
                columns: new[] { "project_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_interactions_project_id_requester_connector_id_state",
                table: "interactions",
                columns: new[] { "project_id", "requester_connector_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_interactions_task_id",
                table: "interactions",
                column: "task_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "interactions");

            migrationBuilder.DropColumn(
                name: "interaction_id",
                table: "messages");
        }
    }
}
