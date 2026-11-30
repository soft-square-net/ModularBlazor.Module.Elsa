using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data.Migrations.PostgreSql
{
    /// <inheritdoc />
    public partial class ProviderRecordRuns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActivityId",
                schema: "elsa_events",
                table: "decision_tasks",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "workflow_commands",
                schema: "elsa_events",
                columns: table => new
                {
                    CommandId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    InstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Module = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActionKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActionVersion = table.Column<int>(type: "integer", nullable: false),
                    Envelope = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_commands", x => x.CommandId);
                });

            migrationBuilder.CreateTable(
                name: "workflow_provider_declarations",
                schema: "elsa_events",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Module = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Domain = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Declaration = table.Column<string>(type: "text", nullable: false),
                    SeenAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_provider_declarations", x => new { x.TenantId, x.Module, x.Kind, x.Key, x.Version });
                });

            migrationBuilder.CreateTable(
                name: "workflow_record_runs",
                schema: "elsa_events",
                columns: table => new
                {
                    InstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Domain = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Module = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RecordType = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RecordId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Area = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DefinitionId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    DefinitionVersion = table.Column<int>(type: "integer", nullable: false),
                    EventKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Occurrence = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RecordVersion = table.Column<long>(type: "bigint", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_record_runs", x => x.InstanceId);
                });

            migrationBuilder.CreateTable(
                name: "workflow_signals",
                schema: "elsa_events",
                columns: table => new
                {
                    InstanceId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    Module = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Occurrence = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    TenantId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EventKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EventVersion = table.Column<int>(type: "integer", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: true),
                    ReceivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ConsumedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    ConsumedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workflow_signals", x => new { x.InstanceId, x.Module, x.Occurrence });
                });

            migrationBuilder.CreateIndex(
                name: "IX_workflow_commands_TenantId",
                schema: "elsa_events",
                table: "workflow_commands",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_provider_declarations_TenantId",
                schema: "elsa_events",
                table: "workflow_provider_declarations",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_record_runs_Module_RecordType_RecordId",
                schema: "elsa_events",
                table: "workflow_record_runs",
                columns: new[] { "Module", "RecordType", "RecordId" });

            migrationBuilder.CreateIndex(
                name: "IX_workflow_record_runs_TenantId",
                schema: "elsa_events",
                table: "workflow_record_runs",
                column: "TenantId");

            migrationBuilder.CreateIndex(
                name: "IX_workflow_signals_TenantId",
                schema: "elsa_events",
                table: "workflow_signals",
                column: "TenantId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "workflow_commands",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_provider_declarations",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_record_runs",
                schema: "elsa_events");

            migrationBuilder.DropTable(
                name: "workflow_signals",
                schema: "elsa_events");

            migrationBuilder.DropColumn(
                name: "ActivityId",
                schema: "elsa_events",
                table: "decision_tasks");
        }
    }
}
