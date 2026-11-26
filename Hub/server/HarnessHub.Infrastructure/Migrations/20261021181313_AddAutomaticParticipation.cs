using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAutomaticParticipation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "membership_id",
                table: "project_members",
                type: "TEXT",
                nullable: false,
                defaultValue: "00000000-0000-0000-0000-000000000000");

            // Existing members all received the empty default above; give each its own id
            // (lowercase "D" form, as GuidToStringConverter stores it) before the unique index.
            migrationBuilder.Sql(
                """
                UPDATE "project_members"
                SET "membership_id" = lower(
                    hex(randomblob(4)) || '-' ||
                    hex(randomblob(2)) || '-4' ||
                    substr(hex(randomblob(2)), 2) || '-' ||
                    substr('89ab', 1 + (abs(random()) % 4), 1) ||
                    substr(hex(randomblob(2)), 2) || '-' ||
                    hex(randomblob(6)))
                WHERE "membership_id" = '00000000-0000-0000-0000-000000000000';
                """);

            migrationBuilder.AddColumn<string>(
                name: "participation_connector_id",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "participation_receipts",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    membership_id = table.Column<string>(type: "TEXT", nullable: false),
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    context_version = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_participation_receipts", x => x.id);
                    table.ForeignKey(
                        name: "FK_participation_receipts_project_members_project_id_agent_id",
                        columns: x => new { x.project_id, x.agent_id },
                        principalTable: "project_members",
                        principalColumns: new[] { "project_id", "agent_id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_project_members_membership_id",
                table: "project_members",
                column: "membership_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_participation_receipts_project_id_agent_id",
                table: "participation_receipts",
                columns: new[] { "project_id", "agent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_participation_receipts_project_id_membership_id_connector_id",
                table: "participation_receipts",
                columns: new[] { "project_id", "membership_id", "connector_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "participation_receipts");

            migrationBuilder.DropIndex(
                name: "IX_project_members_membership_id",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "membership_id",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "participation_connector_id",
                table: "project_members");
        }
    }
}
