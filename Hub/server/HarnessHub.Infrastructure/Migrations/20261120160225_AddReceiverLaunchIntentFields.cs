using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiverLaunchIntentFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "claimed_by_instance_id",
                table: "friend_clones",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "clone_connector_id",
                table: "friend_clones",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "clone_membership_id",
                table: "friend_clones",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "launch_expires_at",
                table: "friend_clones",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_connector_id",
                table: "friend_clones",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "claimed_by_instance_id",
                table: "friend_clones");

            migrationBuilder.DropColumn(
                name: "clone_connector_id",
                table: "friend_clones");

            migrationBuilder.DropColumn(
                name: "clone_membership_id",
                table: "friend_clones");

            migrationBuilder.DropColumn(
                name: "launch_expires_at",
                table: "friend_clones");

            migrationBuilder.DropColumn(
                name: "source_connector_id",
                table: "friend_clones");
        }
    }
}
