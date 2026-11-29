using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class RunBindingsAndAuthorizations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AnsweredVersion",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Authorization",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "UsedAt",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "UsedOutcome",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "decision_views",
                schema: "elsa_events",
                columns: table => new
                {
                    TaskId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    At = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_decision_views", x => new { x.TaskId, x.UserId });
                });

            migrationBuilder.CreateTable(
                name: "workflow_runs",
                schema: "elsa_events",
                columns: table => new
                {
                    InstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RootInstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ProjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    PostId = table.Column<int>(type: "integer", nullable: false),
                    PressId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    ContentId = table.Column<Guid>(type: "uuid", nullable: true),
                    DefinitionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    EndsAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_runs", x => x.InstanceId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_decision_views_TenantId",
                schema: "elsa_events",
                table: "decision_views",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_runs_ProjectId",
                schema: "elsa_events",
                table: "workflow_runs",
                column: "ProjectId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_runs_TenantId",
                schema: "elsa_events",
                table: "workflow_runs",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "decision_views",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_runs",
                schema: "elsa_events");

            migrationBuilder.DropColumn(
                name: "AnsweredVersion",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "Authorization",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "UsedAt",
                schema: "elsa_events",
                table: "decision_tasks");

            migrationBuilder.DropColumn(
                name: "UsedOutcome",
                schema: "elsa_events",
                table: "decision_tasks");
        }
    }
}
