using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverExtensions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "extension_selection_json",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "receiver_extension_catalogs",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    access_token_id = table.Column<string>(type: "TEXT", nullable: false),
                    catalog_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    catalog_json = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_extension_catalogs", x => x.connector_id);
                    table.ForeignKey(
                        name: "FK_receiver_extension_catalogs_connectors_connector_id",
                        column: x => x.connector_id,
                        principalTable: "connectors",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "receiver_extension_catalogs");

            migrationBuilder.DropColumn(
                name: "extension_selection_json",
                table: "project_members");
        }
    }
}
