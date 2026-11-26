using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConversationBranchWorkspace : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "session_workspace_override",
                table: "project_members",
                type: "TEXT",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "workspace_path",
                table: "conversation_branches",
                type: "TEXT",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "session_workspace_override",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "workspace_path",
                table: "conversation_branches");
        }
    }
}
