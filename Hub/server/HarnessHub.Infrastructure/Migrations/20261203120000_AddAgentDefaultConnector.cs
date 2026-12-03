using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HarnessHub.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentDefaultConnector : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "default_connector_id",
                table: "agents",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "default_connector_id",
                table: "agents");
        }
    }
}
