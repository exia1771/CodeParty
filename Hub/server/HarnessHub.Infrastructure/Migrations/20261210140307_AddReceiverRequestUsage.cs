using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverRequestUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_request_usage",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    request_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    entry_id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    request_key = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    source = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    revision = table.Column<long>(type: "INTEGER", nullable: false),
                    entry_json = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_request_usage", x => new { x.connector_id, x.request_id });
                    table.ForeignKey(
                        name: "FK_receiver_request_usage_receiver_usage_entries_connector_id_entry_id",
                        columns: x => new { x.connector_id, x.entry_id },
                        principalTable: "receiver_usage_entries",
                        principalColumns: new[] { "connector_id", "entry_id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_receiver_request_usage_connector_id_entry_id",
                table: "receiver_request_usage",
                columns: new[] { "connector_id", "entry_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_request_usage");
        }
    }
}
