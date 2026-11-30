using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// One database for all tenants (<c>Elsa:PerTenantDatabases</c> off). Every tenant ships the same definition ids, so
/// the module puts the tenant into Elsa's unique index on them; from then on only Elsa's tenant filter keeps one
/// tenant's definition apart from another's.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class SharedDatabaseRuns(PostgresServer postgres)
{
    private const string A = Tenants.A;
    private const string B = Tenants.B;
    private const string Id = "shipped-sample";

    // Elsa's own index, as its migrations make it.
    private const string ElsasIndex = """
        DROP INDEX elsa."IX_WorkflowDefinition_DefinitionId_Version";
        CREATE UNIQUE INDEX "IX_WorkflowDefinition_DefinitionId_Version"
            ON elsa."WorkflowDefinitions" ("DefinitionId", "Version");
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_tenant_gets_the_default_workflows_also_after_a_restart()
    {
        var database = await postgres.NewDatabaseAsync(Ct);
        await using (var first = await StartAsync(database))
        {
            foreach (var tenant in new[] { A, B })
                (await ImportAsync(first, tenant)).ShouldAllBe(r => r.Outcome == ShippedImportOutcome.Imported);
        }

        await using var again = await StartAsync(database);
        foreach (var tenant in new[] { A, B })
        {
            var results = await ImportAsync(again, tenant);
            results.ShouldNotBeEmpty();
            results.ShouldAllBe(r => r.Outcome == ShippedImportOutcome.Unchanged);
        }
    }

    [Fact]
    public async Task A_database_with_Elsas_own_index_is_widened_at_the_next_start()
    {
        var database = await postgres.NewDatabaseAsync(Ct);
        await using (var before = await StartAsync(database))
        {
            await ExecuteAsync(database, ElsasIndex);
            await ImportAsync(before, A);
            // What happened until now: the second tenant is refused.
            (await Should.ThrowAsync<Exception>(() => ImportAsync(before, B)))
                .ToString().ShouldContain("IX_WorkflowDefinition_DefinitionId_Version");
        }

        await using var after = await StartAsync(database);

        (await ImportAsync(after, A)).ShouldAllBe(r => r.Outcome == ShippedImportOutcome.Unchanged);
        (await ImportAsync(after, B)).ShouldAllBe(r => r.Outcome == ShippedImportOutcome.Imported);
    }

    [Theory]
    [InlineData("\"TenantId\"")]
    [InlineData("NULL")] // PostgreSQL's unique indexes let NULLs repeat unless told otherwise
    public async Task A_definition_version_still_cannot_repeat_within_a_tenant(string tenantColumn)
    {
        var database = await postgres.NewDatabaseAsync(Ct);
        await using var replica = await StartAsync(database);
        await ImportAsync(replica, A);
        var columns = await ScalarAsync<string>(database,
            "select string_agg(format('%I', column_name), ',' order by ordinal_position) from information_schema.columns " +
            "where table_schema = 'elsa' and table_name = 'WorkflowDefinitions'");
        if (tenantColumn == "NULL")
            await ExecuteAsync(database, "update elsa.\"WorkflowDefinitions\" set \"TenantId\" = NULL where \"TenantId\" = '" + A + "'");
        var values = columns.Split(',')
            .Select(c => c == "\"Id\"" ? "\"Id\" || '-again'" : c == "\"TenantId\"" ? tenantColumn : c);

        var refused = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(database,
            $"insert into elsa.\"WorkflowDefinitions\" ({columns}) select {string.Join(",", values)} " +
            "from elsa.\"WorkflowDefinitions\" where \"DefinitionId\" = 'newsroom-run-post'"));

        refused.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        refused.ConstraintName.ShouldBe("IX_WorkflowDefinition_DefinitionId_Version");
    }

    [Fact]
    public async Task A_module_that_may_not_migrate_leaves_the_index_alone()
    {
        var database = await postgres.NewDatabaseAsync(Ct);
        await using (await StartAsync(database)) await ExecuteAsync(database, ElsasIndex);

        await using var replica = await StartAsync(database, new() { ["Elsa:RunMigrations"] = "false" });

        (await ScalarAsync<string>(database,
                "select indexdef from pg_indexes where indexname = 'IX_WorkflowDefinition_DefinitionId_Version'"))
            .ShouldNotContain("TenantId");
    }

    [Fact]
    public async Task One_tenant_running_upgrading_or_deleting_a_definition_leaves_the_others_alone()
    {
        var database = await postgres.NewDatabaseAsync(Ct);
        var folder = Directory.CreateTempSubdirectory("shared").FullName;
        var v1 = PerTenantDatabaseRuns.Sample.Replace("\r\n", "\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "sample-v1.json"), v1, Ct);
        var settings = new Dictionary<string, string?> { ["Elsa:ShippedWorkflows"] = folder };
        try
        {
            string runOfA, runOfB;
            await using (var first = await StartAsync(database, settings))
            {
                await ImportAsync(first, A);
                await ImportAsync(first, B);
                runOfA = await RunAsync(first, A);
                runOfB = await RunAsync(first, B);
                await UntilStatusAsync(first, A, runOfA, WorkflowSubStatus.Suspended);
                await UntilStatusAsync(first, B, runOfB, WorkflowSubStatus.Suspended);

                // The same event name: one tenant's wakes its own run only.
                await PublishEventAsync(first, A);
                await UntilStatusAsync(first, A, runOfA, WorkflowSubStatus.Finished);
                await Task.Delay(1000, Ct);
                (await StatusAsync(first, B, runOfB)).ShouldBe(WorkflowSubStatus.Suspended);
                // Neither sees the other's run.
                (await StatusAsync(first, A, runOfB)).ShouldBeNull();
                (await StatusAsync(first, B, runOfA)).ShouldBeNull();
            }

            await File.WriteAllTextAsync(Path.Combine(folder, "sample-v2.json"),
                v1.Replace("\"version\": 1,\n  \"name\"", "\"version\": 2,\n  \"name\""), Ct);
            await using var replica = await StartAsync(database, settings);
            var untouched = await RowsOfAsync(database, B);
            untouched.ShouldNotBeEmpty();

            // Publishing a version unpublishes the earlier one: of this tenant only.
            await ImportAsync(replica, A);
            (await PublishedVersionAsync(replica, A)).ShouldBe(2);
            (await PublishedVersionAsync(replica, B)).ShouldBe(1);
            (await RowsOfAsync(database, B)).ShouldBe(untouched);

            // Deleting by definition id takes the tenant's definitions and runs, and nothing of another's.
            await replica.InTenantAsync(A, async (services, ct) =>
                await services.GetRequiredService<IWorkflowDefinitionManager>().DeleteByDefinitionIdAsync(Id, ct));
            (await PublishedVersionAsync(replica, A)).ShouldBeNull();
            (await StatusAsync(replica, A, runOfA)).ShouldBeNull();
            (await RowsOfAsync(database, B)).ShouldBe(untouched);

            await PublishEventAsync(replica, B);
            await UntilStatusAsync(replica, B, runOfB, WorkflowSubStatus.Finished);
        }
        finally { Directory.Delete(folder, true); }
    }

    private Task<Replica> StartAsync(string database, Dictionary<string, string?>? settings = null) =>
        Replica.StartAsync(database, new FakePlatform(), new RecordingMessenger(), settings);

    private static Task<IReadOnlyList<ShippedImport>> ImportAsync(Replica replica, string tenant) =>
        replica.InTenantAsync(tenant,
            (services, ct) => services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(ct));

    private static Task<string> RunAsync(Replica replica, string tenant) =>
        replica.InTenantAsync(tenant, async (services, ct) =>
        {
            var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(ct);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(Id, VersionOptions.Published)
            }, ct);
            return client.WorkflowInstanceId;
        });

    private static Task PublishEventAsync(Replica replica, string tenant) =>
        replica.InTenantAsync(tenant, async (services, ct) =>
        {
            await services.GetRequiredService<IEventPublisher>().PublishAsync("trial-reviewed", cancellationToken: ct);
            return true;
        });

    private static async Task<WorkflowSubStatus?> StatusAsync(Replica replica, string tenant, string run) =>
        (await replica.InstancesAsync(tenant)).SingleOrDefault(i => i.Id == run)?.SubStatus;

    private static async Task UntilStatusAsync(Replica replica, string tenant, string run, WorkflowSubStatus status)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (await StatusAsync(replica, tenant, run) != status)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Run {run} of {tenant} did not become {status}.");
            await Task.Delay(200, Ct);
        }
    }

    private static Task<int?> PublishedVersionAsync(Replica replica, string tenant) =>
        replica.InTenantAsync(tenant, async (services, ct) =>
            (await services.GetRequiredService<IWorkflowDefinitionStore>().FindAsync(new WorkflowDefinitionFilter
            {
                DefinitionId = Id, VersionOptions = VersionOptions.Published
            }, ct))?.Version);

    /// <summary>The tenant's rows of the sample's definition, whole, as text.</summary>
    private static async Task<List<string>> RowsOfAsync(string database, string tenant)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "select x::text from elsa.\"WorkflowDefinitions\" x where \"DefinitionId\" = @id and \"TenantId\" = @tenant " +
            "order by \"Version\"", connection);
        command.Parameters.AddWithValue("id", Id);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<string>();
        while (await reader.ReadAsync(Ct)) rows.Add(reader.GetString(0));
        return rows;
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<T> ScalarAsync<T>(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }
}
