using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class RecordApprovers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Approvers",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApproversAction",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ApproversActionVersion",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Approvers",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "ApproversAction",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "ApproversActionVersion",
                schema: "elsa_events",
                table: "decision_tasks");
        }
    }
}
