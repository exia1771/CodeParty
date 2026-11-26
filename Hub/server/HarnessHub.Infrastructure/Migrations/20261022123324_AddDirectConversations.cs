using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDirectConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "conversation_kind",
                table: "projects",
                type: "TEXT",
                maxLength: 20,
                nullable: false,
                defaultValue: "group");

            migrationBuilder.AddColumn<string>(
                name: "direct_agent_id",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reply_to_message_id",
                table: "messages",
                type: "TEXT",
                nullable: true);

            // Replies written before this column existed were flattened to their thread root;
            // using the root as the known reply target preserves the best available history.
            migrationBuilder.Sql(
                "UPDATE messages SET reply_to_message_id = parent_message_id WHERE parent_message_id IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_projects_team_id_direct_agent_id",
                table: "projects",
                columns: new[] { "team_id", "direct_agent_id" },
                unique: true,
                filter: "direct_agent_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_projects_team_id_direct_agent_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "conversation_kind",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "direct_agent_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "reply_to_message_id",
                table: "messages");
        }
    }
}
