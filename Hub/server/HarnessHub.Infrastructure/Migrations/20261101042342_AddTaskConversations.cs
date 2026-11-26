using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTaskConversations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "archived_at",
                table: "tasks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "group_project_id",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "root_task_id",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "task_archived_at",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "task_description",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "task_directory_unavailable",
                table: "projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "task_history",
                table: "projects",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_projects_group_project_id",
                table: "projects",
                column: "group_project_id");

            migrationBuilder.CreateIndex(
                name: "IX_projects_root_task_id",
                table: "projects",
                column: "root_task_id",
                unique: true,
                filter: "root_task_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_projects_group_project_id",
                table: "projects");

            migrationBuilder.DropIndex(
                name: "IX_projects_root_task_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "archived_at",
                table: "tasks");

            migrationBuilder.DropColumn(
                name: "group_project_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "root_task_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "task_archived_at",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "task_description",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "task_directory_unavailable",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "task_history",
                table: "projects");
        }
    }
}
