using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverRuntimeAndThoughts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "runtime_json",
                table: "receiver_reports",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "runtime_observed_at",
                table: "receiver_reports",
                type: "TEXT",
                nullable: true);

            // 显示思考过程 defaults to on for existing friends (acp-participation §15.3); new rows
            // always write the entity value, so this column default only fills old rows.
            migrationBuilder.AddColumn<bool>(
                name: "show_thoughts",
                table: "agents",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateTable(
                name: "message_thoughts",
                columns: table => new
                {
                    message_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    text = table.Column<string>(type: "TEXT", nullable: false),
                    chunk_count = table.Column<int>(type: "INTEGER", nullable: false),
                    truncated = table.Column<bool>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_message_thoughts", x => x.message_id);
                    table.CheckConstraint("ck_message_thoughts_chunk_count", "chunk_count >= 0");
                    table.CheckConstraint("ck_message_thoughts_truncated", "truncated IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_message_thoughts_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_message_thoughts_messages_message_id",
                        column: x => x.message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_message_thoughts_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_message_thoughts_agent_id",
                table: "message_thoughts",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_message_thoughts_project_id",
                table: "message_thoughts",
                column: "project_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "message_thoughts");

            migrationBuilder.DropColumn(
                name: "runtime_json",
                table: "receiver_reports");

            migrationBuilder.DropColumn(
                name: "runtime_observed_at",
                table: "receiver_reports");

            migrationBuilder.DropColumn(
                name: "show_thoughts",
                table: "agents");
        }
    }
}
