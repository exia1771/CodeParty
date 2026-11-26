using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFriendClones : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "scope_branch_id",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "friend_clone_names",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    name_key = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_friend_clone_names", x => new { x.project_id, x.branch_id, x.name_key });
                    table.ForeignKey(
                        name: "FK_friend_clone_names_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "friend_clones",
                columns: table => new
                {
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    source_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    source_membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    created_by_membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    created_by_agent_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    start_state = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    start_detail = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    launch_host_key = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    launch_workspace = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_friend_clones", x => x.agent_id);
                    table.ForeignKey(
                        name: "FK_friend_clones_agents_agent_id",
                        column: x => x.agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_usage_entries_connector_id_session_key_turn_key",
                table: "receiver_usage_entries",
                columns: new[] { "connector_id", "session_key", "turn_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_members_scope_branch_id",
                table: "project_members",
                column: "scope_branch_id");

            migrationBuilder.CreateIndex(
                name: "IX_friend_clone_names_agent_id",
                table: "friend_clone_names",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_friend_clones_project_id_branch_id",
                table: "friend_clones",
                columns: new[] { "project_id", "branch_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "friend_clone_names");

            migrationBuilder.DropTable(
                name: "friend_clones");

            migrationBuilder.DropIndex(
                name: "IX_receiver_usage_entries_connector_id_session_key_turn_key",
                table: "receiver_usage_entries");

            migrationBuilder.DropIndex(
                name: "IX_project_members_scope_branch_id",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "scope_branch_id",
                table: "project_members");
        }
    }
}
