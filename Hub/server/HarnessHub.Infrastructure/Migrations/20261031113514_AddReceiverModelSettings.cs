using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverModelSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "receiver_model_settings",
                columns: table => new
                {
                    connector_id = table.Column<string>(type: "TEXT", nullable: false),
                    installation_id = table.Column<string>(type: "TEXT", nullable: false),
                    receiver_instance_id = table.Column<string>(type: "TEXT", nullable: false),
                    access_token_id = table.Column<string>(type: "TEXT", nullable: false),
                    catalog_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    catalog_json = table.Column<string>(type: "TEXT", nullable: false),
                    revision = table.Column<long>(type: "INTEGER", nullable: false),
                    desired_json = table.Column<string>(type: "TEXT", nullable: true),
                    receipt_json = table.Column<string>(type: "TEXT", nullable: true),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_receiver_model_settings", x => x.connector_id);
                    table.CheckConstraint("ck_receiver_model_settings_revision", "revision >= 0");
                    table.ForeignKey(
                        name: "FK_receiver_model_settings_connectors_connector_id",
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
                name: "receiver_model_settings");
        }
    }
}
