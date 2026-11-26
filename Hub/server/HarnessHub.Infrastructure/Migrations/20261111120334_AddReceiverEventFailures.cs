using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverEventFailures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_event_failures",
                columns: table => new
                {
                    failure_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    event_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    generation = table.Column<long>(type: "INTEGER", nullable: false),
                    error_code = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    failed_at = table.Column<string>(type: "TEXT", nullable: false),
                    retry_event_id = table.Column<string>(type: "TEXT", nullable: true),
                    retried_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_event_failures", x => x.failure_id);
                    table.CheckConstraint("ck_receiver_event_failures_attempts", "attempts > 0");
                    table.CheckConstraint("ck_receiver_event_failures_generation", "generation >= 0");
                    table.ForeignKey(
                        name: "FK_receiver_event_failures_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_receiver_event_failures_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_event_failures_connector_id",
                table: "receiver_event_failures",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_event_failures_project_id_membership_id_connector_id_event_id",
                table: "receiver_event_failures",
                columns: new[] { "project_id", "membership_id", "connector_id", "event_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_event_failures");
        }
    }
}
