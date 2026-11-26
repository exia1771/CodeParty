using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBranchGroupMessageNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "notify_unmentioned_members",
                table: "conversation_branches",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE conversation_branches
                SET notify_unmentioned_members = 1
                WHERE deleted_at IS NULL AND EXISTS (
                    SELECT 1 FROM projects
                    WHERE projects.id = conversation_branches.project_id
                      AND projects.direct_agent_id IS NULL
                      AND projects.notify_unmentioned_members = 1
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "notify_unmentioned_members",
                table: "conversation_branches");
        }
    }
}
