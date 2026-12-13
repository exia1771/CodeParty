using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChatDisplayAnchor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "display_anchor_message_id",
                table: "chat_activity_turns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "display_anchor_received_at",
                table: "chat_activity_turns",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "display_anchor_message_id",
                table: "chat_activity_turns");

            migrationBuilder.DropColumn(
                name: "display_anchor_received_at",
                table: "chat_activity_turns");
        }
    }
}
