using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddConversationBranches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_receiver_work_project_id_membership_id",
                table: "receiver_work");

            migrationBuilder.AddColumn<string>(
                name: "branch_id",
                table: "receiver_work",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "route_overrides_instance_id",
                table: "receiver_model_settings",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "active_branch_id",
                table: "projects",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "branch_revision",
                table: "projects",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "model_override_json",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "model_route_receipt_json",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "model_route_revision",
                table: "project_members",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "session_branch_id",
                table: "project_members",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "session_mode",
                table: "project_members",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "branch_id",
                table: "messages",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "context_branch_ids_json",
                table: "messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "conversation_branches",
                columns: table => new
                {
                    branch_id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                    custom_title = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    auto_title = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    created_by_principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    activated_at = table.Column<string>(type: "TEXT", nullable: false),
                    last_message_at = table.Column<string>(type: "TEXT", nullable: true),
                    message_count = table.Column<int>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_conversation_branches", x => x.branch_id);
                    table.CheckConstraint("ck_conversation_branches_message_count", "message_count >= 0");
                    table.CheckConstraint("ck_conversation_branches_ordinal", "ordinal >= 1");
                    table.CheckConstraint("ck_conversation_branches_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_conversation_branches_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            // conversation-branches.md §12: every existing conversation gets its initial branch (ordinal 1)
            // holding all of its messages and work panel rows. Ids are random version-4 UUIDs in the same
            // lowercase text form the Guid converter writes. auto_title needs the C# rule and is filled by
            // the storage initializer after migration.
            migrationBuilder.Sql(
                """
                INSERT INTO "conversation_branches" ("branch_id", "project_id", "ordinal", "custom_title", "auto_title",
                    "created_at", "created_by_principal_id", "activated_at", "last_message_at", "message_count", "version")
                SELECT lower(hex(randomblob(4))) || '-' || lower(hex(randomblob(2))) || '-4' || substr(lower(hex(randomblob(2))), 2) || '-' ||
                       substr('89ab', 1 + (abs(random()) % 4), 1) || substr(lower(hex(randomblob(2))), 2) || '-' || lower(hex(randomblob(6))),
                       p."id", 1, NULL, NULL, p."created_at", 'migration', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'),
                       (SELECT max(m."created_at") FROM "messages" AS m WHERE m."project_id" = p."id"),
                       (SELECT count(*) FROM "messages" AS m WHERE m."project_id" = p."id"), 1
                FROM "projects" AS p;

                UPDATE "projects"
                SET "active_branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "projects"."id" AND b."ordinal" = 1),
                    "branch_revision" = 1;

                UPDATE "messages"
                SET "branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "messages"."project_id" AND b."ordinal" = 1);

                UPDATE "receiver_work"
                SET "branch_id" = (SELECT b."branch_id" FROM "conversation_branches" AS b WHERE b."project_id" = "receiver_work"."project_id" AND b."ordinal" = 1);
                """);

            migrationBuilder.CreateIndex(
                name: "IX_receiver_work_project_id_membership_id_branch_id",
                table: "receiver_work",
                columns: new[] { "project_id", "membership_id", "branch_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_messages_project_id_branch_id_created_at_id",
                table: "messages",
                columns: new[] { "project_id", "branch_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_conversation_branches_project_id_ordinal",
                table: "conversation_branches",
                columns: new[] { "project_id", "ordinal" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "conversation_branches");

            migrationBuilder.DropIndex(
                name: "IX_receiver_work_project_id_membership_id_branch_id",
                table: "receiver_work");

            migrationBuilder.DropIndex(
                name: "IX_messages_project_id_branch_id_created_at_id",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "branch_id",
                table: "receiver_work");

            migrationBuilder.DropColumn(
                name: "route_overrides_instance_id",
                table: "receiver_model_settings");

            migrationBuilder.DropColumn(
                name: "active_branch_id",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "branch_revision",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "model_override_json",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "model_route_receipt_json",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "model_route_revision",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_branch_id",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "session_mode",
                table: "project_members");

            migrationBuilder.DropColumn(
                name: "branch_id",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "context_branch_ids_json",
                table: "messages");

            migrationBuilder.CreateIndex(
                name: "IX_receiver_work_project_id_membership_id",
                table: "receiver_work",
                columns: new[] { "project_id", "membership_id" },
                unique: true);
        }
    }
}
