using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class WorkflowProblems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OverAt",
                schema: "elsa_events",
                table: "workflow_record_runs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "workflow_problem_alerts",
                schema: "elsa_events",
                columns: table => new
                {
                    ProblemId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_problem_alerts", x => new { x.ProblemId, x.UserId });
                });

            migrationBuilder.CreateTable(
                name: "workflow_problem_contacts",
                schema: "elsa_events",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AddedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AddedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_problem_contacts", x => new { x.TenantId, x.UserId });
                });

            migrationBuilder.CreateTable(
                name: "workflow_problems",
                schema: "elsa_events",
                columns: table => new
                {
                    Id = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Key = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Module = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Record = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    DefinitionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    WorkflowName = table.Column<string>(type: "text", nullable: true),
                    InstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Occurrence = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RaisedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ClosedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    HandledBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    Version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_problems", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_workflow_problem_alerts_TenantId",
                schema: "elsa_events",
                table: "workflow_problem_alerts",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_problem_contacts_TenantId",
                schema: "elsa_events",
                table: "workflow_problem_contacts",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_problems_InstanceId",
                schema: "elsa_events",
                table: "workflow_problems",
                column: "InstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_problems_TenantId",
                schema: "elsa_events",
                table: "workflow_problems",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_problems_TenantId_Key",
                schema: "elsa_events",
                table: "workflow_problems",
                columns: new[] { "TenantId", "Key" },
                unique: true,
                filter: "\"ClosedAt\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "workflow_problem_alerts",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_problem_contacts",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_problems",
                schema: "elsa_events");

            migrationBuilder.DropColumn(
                name: "OverAt",
                schema: "elsa_events",
                table: "workflow_record_runs");
        }
    }
}
