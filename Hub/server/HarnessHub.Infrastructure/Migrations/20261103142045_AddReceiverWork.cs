using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverWork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_work",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    generation = table.Column<long>(type: "INTEGER", nullable: false),
                    session_key = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    revision = table.Column<long>(type: "INTEGER", nullable: false),
                    received_at = table.Column<string>(type: "TEXT", nullable: false),
                    snapshot_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_work", x => x.id);
                    table.CheckConstraint("ck_receiver_work_generation", "generation >= 0");
                    table.CheckConstraint("ck_receiver_work_revision", "revision >= 1");
                    table.ForeignKey(
                        name: "FK_receiver_work_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_work_agent_id",
                table: "receiver_work",
                column: "agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_work_project_id_agent_id",
                table: "receiver_work",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_work_project_id_membership_id",
                table: "receiver_work",
                columns: new[] { "project_id", "membership_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_work");
        }
    }
}
