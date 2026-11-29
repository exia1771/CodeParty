using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddKeyVaultWebsiteAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "category",
                table: "key_vault_entries",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "general");

            migrationBuilder.AddColumn<string>(
                name: "site_domain",
                table: "key_vault_entries",
                type: "TEXT",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "site_origin",
                table: "key_vault_entries",
                type: "TEXT",
                maxLength: 270,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "site_origin",
                table: "key_vault_grants",
                type: "TEXT",
                maxLength: 270,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "category_snapshot",
                table: "key_vault_usage_logs",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "general");

            migrationBuilder.AddColumn<string>(
                name: "site_domain_snapshot",
                table: "key_vault_usage_logs",
                type: "TEXT",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "site_origin_snapshot",
                table: "key_vault_usage_logs",
                type: "TEXT",
                maxLength: 270,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "category_snapshot",
                table: "key_vault_audit_logs",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "general");

            migrationBuilder.AddColumn<string>(
                name: "site_domain_snapshot",
                table: "key_vault_audit_logs",
                type: "TEXT",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "site_origin_snapshot",
                table: "key_vault_audit_logs",
                type: "TEXT",
                maxLength: 270,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_category_site_domain_deleted_at_updated_at",
                table: "key_vault_entries",
                columns: new[] { "category", "site_domain", "deleted_at", "updated_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_entries_site_origin_deleted_at",
                table: "key_vault_entries",
                columns: new[] { "site_origin", "deleted_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_usage_logs_category_snapshot_site_domain_snapshot_started_at",
                table: "key_vault_usage_logs",
                columns: new[] { "category_snapshot", "site_domain_snapshot", "started_at" });

            migrationBuilder.CreateIndex(
                name: "IX_key_vault_audit_logs_category_snapshot_site_domain_snapshot_occurred_at",
                table: "key_vault_audit_logs",
                columns: new[] { "category_snapshot", "site_domain_snapshot", "occurred_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_key_vault_entries_category_site_domain_deleted_at_updated_at",
                table: "key_vault_entries");

            migrationBuilder.DropIndex(
                name: "IX_key_vault_entries_site_origin_deleted_at",
                table: "key_vault_entries");

            migrationBuilder.DropIndex(
                name: "IX_key_vault_usage_logs_category_snapshot_site_domain_snapshot_started_at",
                table: "key_vault_usage_logs");

            migrationBuilder.DropIndex(
                name: "IX_key_vault_audit_logs_category_snapshot_site_domain_snapshot_occurred_at",
                table: "key_vault_audit_logs");

            migrationBuilder.DropColumn(
                name: "category",
                table: "key_vault_entries");

            migrationBuilder.DropColumn(
                name: "site_domain",
                table: "key_vault_entries");

            migrationBuilder.DropColumn(
                name: "site_origin",
                table: "key_vault_entries");

            migrationBuilder.DropColumn(
                name: "site_origin",
                table: "key_vault_grants");

            migrationBuilder.DropColumn(
                name: "category_snapshot",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "site_domain_snapshot",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "site_origin_snapshot",
                table: "key_vault_usage_logs");

            migrationBuilder.DropColumn(
                name: "category_snapshot",
                table: "key_vault_audit_logs");

            migrationBuilder.DropColumn(
                name: "site_domain_snapshot",
                table: "key_vault_audit_logs");

            migrationBuilder.DropColumn(
                name: "site_origin_snapshot",
                table: "key_vault_audit_logs");
        }
    }
}
