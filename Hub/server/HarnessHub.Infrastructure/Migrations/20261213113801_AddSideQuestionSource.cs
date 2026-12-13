using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSideQuestionSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "side_question_recipient_agent_id",
                table: "conversation_branches",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "side_question_source_branch_id",
                table: "conversation_branches",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "side_question_source_message_id",
                table: "conversation_branches",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "side_question_recipient_agent_id",
                table: "conversation_branches");

            migrationBuilder.DropColumn(
                name: "side_question_source_branch_id",
                table: "conversation_branches");

            migrationBuilder.DropColumn(
                name: "side_question_source_message_id",
                table: "conversation_branches");
        }
    }
}
