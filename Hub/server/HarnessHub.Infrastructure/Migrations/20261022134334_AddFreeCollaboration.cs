using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddFreeCollaboration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "self_review",
                table: "reviews",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            // Earlier releases refused author reviews, so this normally marks nothing; it keeps
            // any review by the artifact's own run agent from passing as an independent review.
            migrationBuilder.Sql(
                """
                UPDATE reviews SET self_review = 1
                WHERE EXISTS (
                    SELECT 1 FROM artifacts
                    JOIN runs ON runs.id = artifacts.run_id
                    WHERE artifacts.id = reviews.artifact_id AND runs.agent_id = reviews.reviewer_agent_id);
                """);

            // Existing groups keep the rules they were created with: claims need no approval and
            // completion still needs a non-author approval. New groups get flexible from the entity.
            migrationBuilder.AddColumn<string>(
                name: "execution_approval",
                table: "projects",
                type: "TEXT",
                maxLength: 20,
                nullable: false,
                defaultValue: "not_required");

            migrationBuilder.AddColumn<string>(
                name: "review_policy",
                table: "projects",
                type: "TEXT",
                maxLength: 20,
                nullable: false,
                defaultValue: "independent");

            // Direct conversations have no tasks and always read the defaults, old or new.
            migrationBuilder.Sql("UPDATE projects SET review_policy = 'flexible' WHERE direct_agent_id IS NOT NULL;");

            migrationBuilder.AddColumn<string>(
                name: "execution_approval_id",
                table: "messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "proposal_id",
                table: "messages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "open_items_json",
                table: "artifacts",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "summary",
                table: "artifacts",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "execution_approvals",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: false),
                    executor_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    requested_by_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    message_id = table.Column<string>(type: "TEXT", nullable: true),
                    source = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    state = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    note = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    decision_note = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    decided_at = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_execution_approvals", x => x.id);
                    table.CheckConstraint("ck_execution_approvals_source", "source IN ('request', 'proposal')");
                    table.CheckConstraint("ck_execution_approvals_state", "state IN ('pending', 'approved', 'rejected', 'withdrawn', 'closed')");
                    table.CheckConstraint("ck_execution_approvals_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_execution_approvals_agents_executor_agent_id",
                        column: x => x.executor_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_execution_approvals_messages_message_id",
                        column: x => x.message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_execution_approvals_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_execution_approvals_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "task_proposals",
                columns: table => new
                {
                    id = table.Column<string>(type: "TEXT", nullable: false),
                    project_id = table.Column<string>(type: "TEXT", nullable: false),
                    message_id = table.Column<string>(type: "TEXT", nullable: false),
                    proposer_agent_id = table.Column<string>(type: "TEXT", nullable: false),
                    proposer_principal_id = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    description = table.Column<string>(type: "TEXT", nullable: false),
                    acceptance_json = table.Column<string>(type: "TEXT", nullable: false),
                    suggested_executor_agent_id = table.Column<string>(type: "TEXT", nullable: true),
                    state = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    revision = table.Column<int>(type: "INTEGER", nullable: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false),
                    task_id = table.Column<string>(type: "TEXT", nullable: true),
                    execution_approval_id = table.Column<string>(type: "TEXT", nullable: true),
                    decision_note = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    decided_at = table.Column<string>(type: "TEXT", nullable: true),
                    created_at = table.Column<string>(type: "TEXT", nullable: false),
                    updated_at = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_proposals", x => x.id);
                    table.CheckConstraint("ck_task_proposals_revision", "revision >= 1");
                    table.CheckConstraint("ck_task_proposals_state", "state IN ('pending', 'confirmed', 'declined', 'withdrawn')");
                    table.CheckConstraint("ck_task_proposals_version", "version >= 1");
                    table.ForeignKey(
                        name: "FK_task_proposals_agents_proposer_agent_id",
                        column: x => x.proposer_agent_id,
                        principalTable: "agents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_proposals_messages_message_id",
                        column: x => x.message_id,
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_proposals_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_task_proposals_tasks_task_id",
                        column: x => x.task_id,
                        principalTable: "tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_execution_approvals_executor_agent_id",
                table: "execution_approvals",
                column: "executor_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_execution_approvals_message_id",
                table: "execution_approvals",
                column: "message_id");

            migrationBuilder.CreateIndex(
                name: "IX_execution_approvals_project_id_created_at_id",
                table: "execution_approvals",
                columns: new[] { "project_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_execution_approvals_task_id_executor_agent_id",
                table: "execution_approvals",
                columns: new[] { "task_id", "executor_agent_id" });

            migrationBuilder.CreateIndex(
                name: "ux_execution_approvals_pending",
                table: "execution_approvals",
                columns: new[] { "task_id", "executor_agent_id" },
                unique: true,
                filter: "state = 'pending'");

            migrationBuilder.CreateIndex(
                name: "IX_task_proposals_message_id",
                table: "task_proposals",
                column: "message_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_task_proposals_project_id_created_at_id",
                table: "task_proposals",
                columns: new[] { "project_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_task_proposals_proposer_agent_id",
                table: "task_proposals",
                column: "proposer_agent_id");

            migrationBuilder.CreateIndex(
                name: "IX_task_proposals_task_id",
                table: "task_proposals",
                column: "task_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "execution_approvals");

            migrationBuilder.DropTable(
                name: "task_proposals");

            migrationBuilder.DropColumn(
                name: "self_review",
                table: "reviews");

            migrationBuilder.DropColumn(
                name: "execution_approval",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "review_policy",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "execution_approval_id",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "proposal_id",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "open_items_json",
                table: "artifacts");

            migrationBuilder.DropColumn(
                name: "summary",
                table: "artifacts");
        }
    }
}
