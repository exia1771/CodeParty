using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverTurnStops : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_turn_stops",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    request_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    generation = table.Column<long>(type: "INTEGER", nullable: false),
                    execution_id = table.Column<string>(type: "TEXT", nullable: false),
                    action_id = table.Column<string>(type: "TEXT", maxLength: 33, nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    requested_at = table.Column<string>(type: "TEXT", nullable: false),
                    completed_at = table.Column<string>(type: "TEXT", nullable: true),
                    error_code = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_turn_stops", x => x.id);
                    table.CheckConstraint("ck_receiver_turn_stops_generation", "generation >= 0");
                    table.CheckConstraint("ck_receiver_turn_stops_state", "state IN ('requested', 'interrupted', 'already_finished', 'failed')");
                    table.ForeignKey(
                        name: "FK_receiver_turn_stops_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_receiver_turn_stops_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_turn_stops_connector_id",
                table: "receiver_turn_stops",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_turn_stops_project_id_membership_id_connector_id_generation_action_id",
                table: "receiver_turn_stops",
                columns: new[] { "project_id", "membership_id", "connector_id", "generation", "action_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_turn_stops_request_id",
                table: "receiver_turn_stops",
                column: "request_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_turn_stops");
        }
    }
}
