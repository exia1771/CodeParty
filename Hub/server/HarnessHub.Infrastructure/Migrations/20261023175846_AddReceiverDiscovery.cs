using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverDiscovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_credentials",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    label = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    token_digest = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    last_used_at = table.Column<string>(type: "TEXT", nullable: true),
                    revoked_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_credentials", x => x.id);
                    table.ForeignKey(
                        name: "FK_receiver_credentials_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "discovered_receivers",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    credential_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: false),
                    status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    harness_name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    harness_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    receiver_name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    receiver_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    host = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    suggested_name = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    entry_type = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    capabilities_json = table.Column<string>(type: "TEXT", nullable: false),
                    proposed_token_digest = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    first_seen_at = table.Column<string>(type: "TEXT", nullable: false),
                    last_seen_at = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    connector_id = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_discovered_receivers", x => x.id);
                    table.CheckConstraint("ck_discovered_receivers_status", "status IN ('pending', 'accepted', 'dismissed')");
                    table.ForeignKey(
                        name: "FK_discovered_receivers_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_discovered_receivers_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_discovered_receivers_receiver_credentials_credential_id",
                        column: x => x.credential_id,
                        principalTable: "receiver_credentials",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_discovered_receivers_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_discovered_receivers_agent_id",
                table: "discovered_receivers",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_discovered_receivers_connector_id",
                table: "discovered_receivers",
                column: "connector_id");

            migrationBuilder.CreateIndex(
                name: "IX_discovered_receivers_credential_id_installation_id",
                table: "discovered_receivers",
                columns: new[] { "credential_id", "installation_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_discovered_receivers_team_id_status",
                table: "discovered_receivers",
                columns: new[] { "team_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_credentials_team_id",
                table: "receiver_credentials",
                column: "team_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_credentials_token_digest",
                table: "receiver_credentials",
                column: "token_digest",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "discovered_receivers");

            migrationBuilder.DropTable(
                name: "receiver_credentials");
        }
    }
}
