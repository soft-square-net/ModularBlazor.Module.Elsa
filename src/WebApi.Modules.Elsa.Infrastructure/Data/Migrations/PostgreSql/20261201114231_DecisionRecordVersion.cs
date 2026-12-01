using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class DecisionRecordVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AskedOfRecord",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "RecordVersion",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AskedOfRecord",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "RecordVersion",
                schema: "elsa_events",
                table: "decision_tasks");
        }
    }
}
