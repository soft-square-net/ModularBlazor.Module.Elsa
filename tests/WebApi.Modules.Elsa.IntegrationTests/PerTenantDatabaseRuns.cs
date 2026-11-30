using Elsa.Scheduling.Activities;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>One engine per tenant, each in the "elsa" schema of the tenant's own database.</summary>
[Collection(EngineTests.Collection)]
public sealed class PerTenantDatabaseRuns(PostgresServer postgres, ITestOutputHelper output)
{
    private const string Acme = "acme";
    private const string Globex = "globex";
    private const string Shipped = "shipped-sample";
    private const string DefaultPost = "newsroom-run-post";

    // A shipped file for these tests: write a line, wait for an event, write another.
    internal const string Sample = """
        {
          "definitionId": "shipped-sample",
          "version": 1,
          "name": "Sample",
          "root": {
            "type": "Elsa.Flowchart", "version": 1, "id": "flow", "nodeId": "flow", "name": "flow",
            "metadata": {}, "customProperties": {},
            "activities": [
              { "type": "Elsa.WriteLine", "version": 1, "id": "start", "nodeId": "flow:start", "name": "start",
                "text": { "typeName": "String", "expression": { "type": "Literal", "value": "review started" } } },
              { "type": "Elsa.Event", "version": 1, "id": "wait", "nodeId": "flow:wait", "name": "wait",
                "eventName": { "typeName": "String", "expression": { "type": "Literal", "value": "trial-reviewed" } },
                "canStartWorkflow": false },
              { "type": "Elsa.WriteLine", "version": 1, "id": "done", "nodeId": "flow:done", "name": "done",
                "text": { "typeName": "String", "expression": { "type": "Literal", "value": "review done (v1)" } } }
            ],
            "connections": [
              { "source": { "activity": "start", "port": "Done" }, "target": { "activity": "wait", "port": "In" } },
              { "source": { "activity": "wait", "port": "Done" }, "target": { "activity": "done", "port": "In" } }
            ]
          }
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Sequence WaitFor(string eventName, string marker) => new()
    {
        Activities = { new WriteLine(marker), new Event(eventName), new WriteLine(marker + " done") }
    };

    [Fact]
    public async Task Each_tenant_keeps_its_rows_in_its_own_database_also_under_the_same_definition_id()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme, Globex);
        await using var replica = await TenantReplica.StartAsync(cluster);

        await replica.PublishAsync(Acme, "same-id", WaitFor("go", "MARKER-ACME"));
        await replica.PublishAsync(Globex, "same-id", WaitFor("go", "MARKER-GLOBEX"));
        var acme = await replica.RunAsync(Acme, "same-id", "same-instance");
        var globex = await replica.RunAsync(Globex, "same-id", "same-instance");
        await replica.WaitForAsync(Acme, acme, WorkflowSubStatus.Suspended);
        await replica.WaitForAsync(Globex, globex, WorkflowSubStatus.Suspended);

        // One tenant's event wakes its own instance only, although ids and event names are the same.
        await replica.PublishEventAsync(Acme, "go");
        await replica.WaitForAsync(Acme, acme, WorkflowSubStatus.Finished);
        await Task.Delay(1000, Ct);
        (await replica.InstanceAsync(Globex, globex))!.SubStatus.ShouldBe(WorkflowSubStatus.Suspended);

        foreach (var (tenant, other, otherMarker) in new[] { (Acme, Globex, "MARKER-GLOBEX"), (Globex, Acme, "MARKER-ACME") })
        {
            var tables = await cluster.QueryAsync(tenant,
                "select table_name, count(*) filter (where column_name = 'TenantId') from information_schema.columns " +
                "where table_schema = 'elsa' group by table_name order by table_name");
            tables.ShouldNotBeEmpty();
            var rowsSeen = 0L;
            foreach (var table in tables.Select(t => (Name: (string)t[0]!, Tenanted: (long)t[1]! > 0)))
            {
                if (table.Name == "__EFMigrationsHistory") continue;
                // Every column of every row, as text: no id, name or payload of the other tenant anywhere.
                var leaked = await cluster.QueryAsync(tenant,
                    $"select count(*) from elsa.\"{table.Name}\" x where x::text like '%{otherMarker}%'");
                leaked[0][0].ShouldBe(0L, $"{tenant}.{table.Name} holds a row of {other}");
                if (!table.Tenanted) continue;
                var owners = await cluster.QueryAsync(tenant,
                    $"select coalesce(\"TenantId\", '<null>'), count(*) from elsa.\"{table.Name}\" group by 1");
                foreach (var owner in owners)
                {
                    // "*" is Elsa's mark for the workflows registered in code, which every engine stores for itself.
                    if ((string)owner[0]! == "*")
                    {
                        var foreign = await cluster.QueryAsync(tenant,
                            $"select count(*) from elsa.\"{table.Name}\" x where \"TenantId\" = '*' and x::text not like '%newsroom-%'");
                        foreign[0][0].ShouldBe(0L, $"{tenant}.{table.Name} has a '*' row that is not a code workflow");
                        output.WriteLine($"{tenant}: elsa.{table.Name}: {owner[1]} rows of the code workflows ('*')");
                        continue;
                    }

                    owner[0].ShouldBe(tenant, $"{tenant}.{table.Name}");
                    rowsSeen += (long)owner[1]!;
                    output.WriteLine($"{tenant}: elsa.{table.Name}: {owner[1]} rows of {owner[0]}");
                }
            }

            rowsSeen.ShouldBeGreaterThan(0);
            var schemas = await cluster.QueryAsync(tenant,
                "select table_schema, count(*) from information_schema.tables where table_schema in ('elsa','public') group by 1");
            output.WriteLine($"{tenant}: " + string.Join(", ", schemas.Select(s => $"{s[1]} tables in {s[0]}")));
        }
    }

    [Fact]
    public async Task A_shipped_file_is_imported_once_never_rewritten_and_instances_keep_their_version()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme, Globex);
        var folder = Directory.CreateTempSubdirectory("shipped").FullName;
        var v1 = Sample.Replace("\r\n", "\n");
        var path = Path.Combine(folder, "trial-review-v1.json");
        await File.WriteAllTextAsync(path, v1, Ct);
        try
        {
            string instance;
            await using (var first = await TenantReplica.StartAsync(cluster, folder))
            {
                foreach (var tenant in new[] { Acme, Globex })
                {
                    var rows = await cluster.QueryAsync(tenant,
                        "select \"DefinitionId\", \"Version\", \"IsPublished\", \"IsReadonly\" from elsa.\"WorkflowDefinitions\"" +
                        $" where \"DefinitionId\" = '{Shipped}'");
                    rows.Count.ShouldBe(1);
                    rows[0].ShouldBe([Shipped, 1, true, true]);
                }

                instance = await first.RunAsync(Acme, Shipped);
                await first.WaitForAsync(Acme, instance, WorkflowSubStatus.Suspended);

                // The same file, only re-indented: still the same version.
                await File.WriteAllTextAsync(path, v1.Replace("\n", "\r\n").Replace("  ", "    "), Ct);
            }

            await using (var again = await TenantReplica.StartAsync(cluster, folder))
                (await ImportAsync(again, Acme)).Single().Outcome.ShouldBe(ShippedImportOutcome.Unchanged);

            // Changed content under the shipped version: refused, and the stored definition stays.
            await File.WriteAllTextAsync(path, v1.Replace("review done (v1)", "TAMPERED"), Ct);
            var before = await StoredAsync(cluster, Acme);
            await using (var tampered = await TenantReplica.StartAsync(cluster, folder))
            {
                var refused = (await ImportAsync(tampered, Acme)).Single();
                refused.Outcome.ShouldBe(ShippedImportOutcome.Refused);
                output.WriteLine(refused.Reason!);
            }

            (await StoredAsync(cluster, Acme)).ShouldBe(before);

            // Version 2 beside the unchanged version 1: another step at the end.
            await File.WriteAllTextAsync(path, v1, Ct);
            await File.WriteAllTextAsync(Path.Combine(folder, "trial-review-v2.json"),
                v1.Replace("\"version\": 1,\n  \"name\"", "\"version\": 2,\n  \"name\"")
                    .Replace("\r\n", "\n").Replace("\"version\": 1,\n  \"name\"", "\"version\": 2,\n  \"name\"")
                    .Replace("review done (v1)", "review done (v2)")
                    .Replace("\"id\": \"done\"", "\"id\": \"done2\"")
                    .Replace("\"nodeId\": \"flow:done\"", "\"nodeId\": \"flow:done2\"")
                    .Replace("\"activity\": \"done\"", "\"activity\": \"done2\""), Ct);

            await using var upgraded = await TenantReplica.StartAsync(cluster, folder);
            var versions = await cluster.QueryAsync(Acme,
                "select \"Version\", \"IsPublished\", \"IsLatest\" from elsa.\"WorkflowDefinitions\"" +
                $" where \"DefinitionId\" = '{Shipped}' order by 1");
            versions.Count.ShouldBe(2);
            versions[0].ShouldBe([1, false, false]);
            versions[1].ShouldBe([2, true, true]);

            await upgraded.PublishEventAsync(Acme, "trial-reviewed");
            var finished = await upgraded.WaitForAsync(Acme, instance, WorkflowSubStatus.Finished);
            finished.Version.ShouldBe(1);
            var ran = (await upgraded.ExecutionsAsync(Acme, instance)).Select(e => e.ActivityId).ToList();
            ran.ShouldContain("done");
            ran.ShouldNotContain("done2");

            var newer = await upgraded.RunAsync(Acme, Shipped);
            (await upgraded.WaitForAsync(Acme, newer, WorkflowSubStatus.Suspended)).Version.ShouldBe(2);
        }
        finally { Directory.Delete(folder, true); }

        static Task<IReadOnlyList<ShippedImport>> ImportAsync(TenantReplica replica, string tenant) =>
            replica.InAsync(tenant, (services, ct) => services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(ct));

        static async Task<string> StoredAsync(TenantCluster cluster, string tenant) =>
            string.Join("\n", (await cluster.QueryAsync(tenant,
                $"select x::text from elsa.\"WorkflowDefinitions\" x where \"DefinitionId\" = '{Shipped}' order by \"Version\""))
                .Select(r => (string)r[0]!));
    }

    [Fact]
    public async Task The_module_ships_its_default_workflows_without_a_folder_setting()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme);
        await using var replica = await TenantReplica.StartAsync(cluster);

        var rows = await cluster.QueryAsync(Acme,
            "select \"DefinitionId\", \"IsPublished\", \"IsReadonly\" from elsa.\"WorkflowDefinitions\"" +
            " where \"DefinitionId\" like 'newsroom-run-%' order by 1");
        rows.Count.ShouldBe(2);
        rows[0].ShouldBe(["newsroom-run-content", true, true]);
        rows[1].ShouldBe([DefaultPost, true, true]);
        var again = await replica.InAsync(Acme,
            (services, ct) => services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(ct));
        again.ShouldAllBe(i => i.Outcome == ShippedImportOutcome.Unchanged);
    }

    [Fact]
    public async Task A_restart_resumes_events_and_timers_and_each_tenant_has_its_own_timers()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme, Globex);
        string waiting, soon, later;
        await using (var first = await TenantReplica.StartAsync(cluster))
        {
            await first.PublishAsync(Acme, "wait", WaitFor("go", "a"));
            await first.PublishAsync(Acme, "delay", new Delay(TimeSpan.FromSeconds(6)));
            await first.PublishAsync(Globex, "delay", new Delay(TimeSpan.FromSeconds(20)));
            waiting = await first.RunAsync(Acme, "wait");
            soon = await first.RunAsync(Acme, "delay");
            later = await first.RunAsync(Globex, "delay");
            await first.WaitForAsync(Globex, later, WorkflowSubStatus.Suspended);
        }

        await using var second = await TenantReplica.StartAsync(cluster);
        await second.WaitForAsync(Acme, soon, WorkflowSubStatus.Finished);
        (await second.InstanceAsync(Globex, later))!.SubStatus.ShouldBe(WorkflowSubStatus.Suspended);
        await second.WaitForAsync(Globex, later, WorkflowSubStatus.Finished, 40);
        await second.PublishEventAsync(Acme, "go");
        await second.WaitForAsync(Acme, waiting, WorkflowSubStatus.Finished);
    }

    [Fact]
    public async Task Two_replicas_share_the_databases_run_each_step_once_and_cover_a_lost_timer()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme, Globex);
        // Both start at once, on empty databases: one at a time migrates and imports.
        var replicas = await Task.WhenAll(TenantReplica.StartAsync(cluster), TenantReplica.StartAsync(cluster));
        await using var first = replicas[0];
        await using var second = replicas[1];
        foreach (var tenant in new[] { Acme, Globex })
            (await cluster.QueryAsync(tenant,
                    $"select count(*) from elsa.\"WorkflowDefinitions\" where \"DefinitionId\" = '{DefaultPost}'"))[0][0]
                .ShouldBe(1L);

        await first.PublishAsync(Acme, "wait", WaitFor("go", "a"));
        var instance = await second.RunAsync(Acme, "wait");
        await first.WaitForAsync(Acme, instance, WorkflowSubStatus.Suspended);
        await Task.WhenAll(first.PublishEventAsync(Acme, "go"), second.PublishEventAsync(Acme, "go"));
        await second.WaitForAsync(Acme, instance, WorkflowSubStatus.Finished);
        await Task.Delay(2000, Ct);
        var executions = await first.ExecutionsAsync(Acme, instance);
        executions.GroupBy(e => e.ActivityNodeId).ShouldAllBe(g => g.Count() == 1);
        foreach (var execution in executions) output.WriteLine(execution.ActivityNodeId + " " + execution.Status);
        executions.Count(e => e.ActivityType == "Elsa.WriteLine").ShouldBe(2);

        // A timer set on a replica that stops is resumed by the other one's sweep.
        await first.PublishAsync(Globex, "delay", new Delay(TimeSpan.FromSeconds(3)));
        var timed = await first.RunAsync(Globex, "delay");
        await first.WaitForAsync(Globex, timed, WorkflowSubStatus.Suspended);
        await first.DisposeAsync();
        await Task.Delay(4000, Ct);
        (await second.InstanceAsync(Globex, timed))!.SubStatus.ShouldBe(WorkflowSubStatus.Suspended);
        (await second.InAsync(Globex, (services, ct) => services.GetRequiredService<OverdueTimers>().ResumeAsync(ct)))
            .ShouldBe(1);
        await second.WaitForAsync(Globex, timed, WorkflowSubStatus.Finished);
    }

    [Fact]
    public async Task A_tenant_is_added_suspended_and_reactivated_while_running()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme, Globex);
        await using var replica = await TenantReplica.StartAsync(cluster);
        await replica.PublishAsync(Globex, "delay", new Delay(TimeSpan.FromSeconds(5)));
        var timed = await replica.RunAsync(Globex, "delay");
        await replica.WaitForAsync(Globex, timed, WorkflowSubStatus.Suspended);
        await replica.PublishAsync(Acme, "wait", WaitFor("go", "a"));
        var waiting = await replica.RunAsync(Acme, "wait");

        // Added: the host runs the tenant initializer.
        await cluster.AddAsync("initech");
        await replica.MigrateAsync("initech");
        await new ElsaTenantEngineInitializer(replica.Engines, Microsoft.Extensions.Logging.Abstractions.NullLogger<ElsaTenantEngines>.Instance)
            .InitializeAsync(cluster.Directory.Find("initech")!, Ct);
        replica.Engines.RunningTenants.ShouldBe([Acme, Globex, "initech"], ignoreOrder: true);
        await replica.PublishAsync("initech", "wait", WaitFor("go", "i"));
        var added = await replica.RunAsync("initech", "wait");
        await replica.WaitForAsync("initech", added, WorkflowSubStatus.Suspended);

        // Suspended: refused at once, the engine goes at the next look, and its timer does not fire.
        cluster.Directory.SetStatus(Globex, TenantStatus.Suspended);
        await Should.ThrowAsync<InvalidOperationException>(() => replica.RunAsync(Globex, "delay"));
        await replica.Engines.ReconcileAsync(Ct);
        replica.Engines.RunningTenants.ShouldBe([Acme, "initech"], ignoreOrder: true);
        await Task.Delay(7000, Ct);
        (await cluster.QueryAsync(Globex,
            $"select \"SubStatus\" from elsa.\"WorkflowInstances\" where \"Id\" = '{timed}'"))[0][0]
            .ShouldBe(nameof(WorkflowSubStatus.Suspended));

        // The others were not disturbed.
        await replica.PublishEventAsync(Acme, "go");
        await replica.WaitForAsync(Acme, waiting, WorkflowSubStatus.Finished);

        // Re-activated: a new engine picks up the stored timer.
        cluster.Directory.SetStatus(Globex, TenantStatus.Active);
        await replica.Engines.ForAsync(Globex, Ct);
        await replica.WaitForAsync(Globex, timed, WorkflowSubStatus.Finished);
    }

    [Fact]
    public async Task A_tenant_on_another_database_engine_has_a_clear_setup_problem()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, Acme);
        cluster.Directory.Put(new TenantInfo("sql", "sql", TenantStatus.Active, [], "mssql", "sql"));
        await using var replica = await TenantReplica.StartAsync(await TenantCluster.CreateAsync(postgres));
        await using var host = TenantReplica.Host(cluster);
        await using var engines = new ElsaTenantEngines(host, TenantReplica.Settings());

        engines.Problem(cluster.Directory.Find("sql")!)!.ShouldContain("PostgreSQL");
        // The initializer does not fail (a failed one is retried on every request); using Elsa does.
        await new ElsaTenantEngineInitializer(engines, Microsoft.Extensions.Logging.Abstractions.NullLogger<ElsaTenantEngines>.Instance)
            .InitializeAsync(cluster.Directory.Find("sql")!, Ct);
        await Should.ThrowAsync<ElsaTenantUnavailableException>(() => engines.ForAsync("sql", Ct));
        engines.RunningTenants.ShouldBeEmpty();
    }
}
