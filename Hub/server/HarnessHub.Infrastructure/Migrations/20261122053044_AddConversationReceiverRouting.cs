using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConversationReceiverRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "receiver_routing_automatic",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "receiver_routing_revision",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "display_name",
                table: "connectors",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "local_workspace_root",
                table: "connectors",
                type: "TEXT",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "receiver_routing_automatic",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "receiver_routing_revision",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "display_name",
                table: "connectors");

            migrationBuilder.DropColumn(
                name: "local_workspace_root",
                table: "connectors");
        }
    }
}
