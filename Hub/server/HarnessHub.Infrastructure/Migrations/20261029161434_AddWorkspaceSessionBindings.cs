using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceSessionBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "history_after_event_seq",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "requested_workspace",
                table: "project_members",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "session_generation",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "session_request_id",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "workspace_receipt_json",
                table: "project_members",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "history_after_event_seq",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "requested_workspace",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_generation",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_request_id",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "workspace_receipt_json",
                table: "project_members");
        }
    }
}
