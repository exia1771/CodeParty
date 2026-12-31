using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    public partial class AddNewConversationServiceTier : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "supports_service_tiers",
                table: "receiver_model_settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "new_conversation_service_tier",
                table: "receiver_model_settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "new_conversation_service_tier_revision",
                table: "receiver_model_settings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn("supports_service_tiers", "receiver_model_settings");
            migrationBuilder.DropColumn("new_conversation_service_tier", "receiver_model_settings");
            migrationBuilder.DropColumn("new_conversation_service_tier_revision", "receiver_model_settings");
        }
    }
}
