using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverGroupWorkflows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "receivers_locked",
                table: "projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "initial_receiver_workspace",
                table: "project_members",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "author_connector_name",
                table: "messages",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "receiver_endpoints",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: true),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: true),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 120, nullable: true),
                    default_workspace = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    path_kind = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    device_fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    browse_roots_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_endpoints", x => x.connector_id);
                    table.ForeignKey(
                        name: "FK_receiver_endpoints_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "receiver_runtime_snapshots",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    generation = table.Column<long>(type: "INTEGER", nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    observed_at = table.Column<string>(type: "TEXT", nullable: false),
                    runtime_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_runtime_snapshots", x => new { x.project_id, x.membership_id, x.branch_id, x.connector_id, x.generation, x.session_key });
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_runtime_snapshots_project_id_session_key",
                table: "receiver_runtime_snapshots",
                columns: new[] { "project_id", "session_key" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_endpoints");

            migrationBuilder.DropTable(
                name: "receiver_runtime_snapshots");

            migrationBuilder.DropColumn(
                name: "receivers_locked",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "initial_receiver_workspace",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "author_connector_name",
                table: "messages");
        }
    }
}
