using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "entity_id",
                table: "commands",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "entity_kind",
                table: "commands",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "project_id",
                table: "commands",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "hub_instance",
                columns: table => new
                {
                    id = table.Column<int>(type: "INTEGER", nullable: false),
                    instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_hub_instance", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "receiver_leases",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    instance_started_at = table.Column<string>(type: "TEXT", nullable: false),
                    max_seq = table.Column<long>(type: "INTEGER", nullable: false),
                    lease_expires_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_leases", x => x.connector_id);
                    table.ForeignKey(
                        name: "FK_receiver_leases_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "receiver_reports",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    instance_started_at = table.Column<string>(type: "TEXT", nullable: false),
                    seq = table.Column<long>(type: "INTEGER", nullable: false),
                    session = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    activity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    state_json = table.Column<string>(type: "TEXT", nullable: false),
                    reported_at = table.Column<string>(type: "TEXT", nullable: false),
                    expires_at = table.Column<string>(type: "TEXT", nullable: false),
                    stopped_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_reports", x => x.id);
                    table.ForeignKey(
                        name: "FK_receiver_reports_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_reports_connector_id",
                table: "receiver_reports",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_reports_project_id_agent_id",
                table: "receiver_reports",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_reports_project_id_membership_id",
                table: "receiver_reports",
                columns: new[] { "project_id", "membership_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "hub_instance");

            migrationBuilder.DropTable(
                name: "receiver_leases");

            migrationBuilder.DropTable(
                name: "receiver_reports");

            migrationBuilder.DropColumn(
                name: "entity_id",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "entity_kind",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "project_id",
                table: "commands");
        }
    }
}
