using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddActivityAttributions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "source_event_id",
                table: "timeline_activities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_event_id",
                table: "receiver_background_tasks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "activity_source_event_id",
                table: "interactions",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "source_event_id",
                table: "timeline_activities");

            migrationBuilder.DropColumn(
                name: "source_event_id",
                table: "receiver_background_tasks");

            migrationBuilder.DropColumn(
                name: "activity_source_event_id",
                table: "interactions");
        }
    }
}
