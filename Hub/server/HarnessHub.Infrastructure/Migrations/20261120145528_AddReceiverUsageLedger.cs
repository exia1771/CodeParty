using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverUsageLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_usage_entries",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    entry_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    turn_key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: true),
                    project_kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    source_event_id = table.Column<string>(type: "TEXT", nullable: true),
                    occurred_at = table.Column<string>(type: "TEXT", nullable: true),
                    observed_at = table.Column<string>(type: "TEXT", nullable: false),
                    received_at = table.Column<string>(type: "TEXT", nullable: false),
                    model_provider = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    model_id = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    usage_json = table.Column<string>(type: "TEXT", nullable: false),
                    cost_json = table.Column<string>(type: "TEXT", nullable: true),
                    attribution = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    covered_by_run = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_usage_entries", x => new { x.connector_id, x.entry_id });
                    table.ForeignKey(
                        name: "FK_receiver_usage_entries_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_receiver_usage_entries_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_usage_entries_agent_id",
                table: "receiver_usage_entries",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_usage_entries_project_id_membership_id",
                table: "receiver_usage_entries",
                columns: new[] { "project_id", "membership_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_usage_entries_team_id_agent_id_occurred_at",
                table: "receiver_usage_entries",
                columns: new[] { "team_id", "agent_id", "occurred_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_usage_entries");
        }
    }
}
