using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskAcceptanceCards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "allow_harness_acceptance_requests",
                table: "projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "acceptance_json",
                table: "interactions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "body_format",
                table: "interactions",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "plain");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "allow_harness_acceptance_requests",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "acceptance_json",
                table: "interactions");

            migrationBuilder.DropColumn(
                name: "body_format",
                table: "interactions");
        }
    }
}
