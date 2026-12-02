using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddKeyVaultBrowserLoginDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "device_bindings_json",
                table: "key_vault_grants",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_connector_id",
                table: "key_vault_usage_logs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_installation_id",
                table: "key_vault_usage_logs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_display_name",
                table: "key_vault_usage_logs",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_connector_id",
                table: "key_vault_audit_logs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_installation_id",
                table: "key_vault_audit_logs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "device_display_name",
                table: "key_vault_audit_logs",
                type: "TEXT",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "device_bindings_json",
                table: "key_vault_grants");

            migrationBuilder.DropColumn(
                name: "device_connector_id",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "device_installation_id",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "device_display_name",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "device_connector_id",
                table: "key_vault_audit_logs");

            migrationBuilder.DropColumn(
                name: "device_installation_id",
                table: "key_vault_audit_logs");

            migrationBuilder.DropColumn(
                name: "device_display_name",
                table: "key_vault_audit_logs");
        }
    }
}
