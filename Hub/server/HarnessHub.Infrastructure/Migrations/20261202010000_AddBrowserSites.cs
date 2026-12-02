using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBrowserSites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "browser_sites_json",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "browser_sites_revision",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "browser_sites_json",
                table: "branch_sessions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "browser_sites_revision",
                table: "branch_sessions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "browser_sites_json",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "browser_sites_revision",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "browser_sites_json",
                table: "branch_sessions");

            migrationBuilder.DropColumn(
                name: "browser_sites_revision",
                table: "branch_sessions");
        }
    }
}
