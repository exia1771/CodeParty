using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddUnifiedExtensions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "enabled",
                table: "shared_mcps",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string>(
                name: "extension_mentions_json",
                table: "messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "shared_skills",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    team_id = table.Column<string>(type: "TEXT", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    display_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    definition_version = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    file_count = table.Column<int>(type: "INTEGER", nullable: false),
                    total_bytes = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false),
                    deleted_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_skills", x => x.id);
                    table.CheckConstraint("ck_shared_skills_version", "version >= 1");
                    table.CheckConstraint("ck_shared_skills_file_count", "file_count >= 1");
                    table.CheckConstraint("ck_shared_skills_total_bytes", "total_bytes >= 0");
                    table.ForeignKey(
                        name: "FK_shared_skills_teams_team_id",
                        column: x => x.team_id,
                        principalTable: "teams",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "shared_skill_files",
                columns: table => new
                {
                    skill_id = table.Column<string>(type: "TEXT", nullable: false),
                    path = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    content_base64 = table.Column<string>(type: "TEXT", nullable: false),
                    byte_size = table.Column<int>(type: "INTEGER", nullable: false),
                    sha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_shared_skill_files", x => new { x.skill_id, x.path });
                    table.CheckConstraint("ck_shared_skill_files_byte_size", "byte_size >= 0");
                    table.ForeignKey(
                        name: "FK_shared_skill_files_shared_skills_skill_id",
                        column: x => x.skill_id,
                        principalTable: "shared_skills",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_shared_skills_team_id",
                table: "shared_skills",
                column: "team_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "shared_skill_files");

            migrationBuilder.DropTable(
                name: "shared_skills");

            migrationBuilder.DropColumn(
                name: "enabled",
                table: "shared_mcps");

            migrationBuilder.DropColumn(
                name: "extension_mentions_json",
                table: "messages");
        }
    }
}
