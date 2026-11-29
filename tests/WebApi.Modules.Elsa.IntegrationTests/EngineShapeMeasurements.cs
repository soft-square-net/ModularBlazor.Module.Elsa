using System.Diagnostics;
using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Features.Services;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Management;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Runtime.Activities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// Trial 1a: measurements behind the choice of one engine per tenant over one engine that picks the connection by
/// tenant. Not checks: they run only with ELSA_TRIAL_MEASURE=1, one at a time (each in a process of its own).
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class EngineShapeMeasurements(PostgresServer postgres, ITestOutputHelper output)
{
    private static readonly string[] Names = [.. Enumerable.Range(1, 20).Select(i => $"tenant{i:00}")];
    private static readonly int[] Steps = [1, 2, 5, 10, 20];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool Measuring => Environment.GetEnvironmentVariable("ELSA_TRIAL_MEASURE") == "1";

    private static Sequence Waiting() => new() { Activities = { new WriteLine("a"), new Event("go"), new WriteLine("b") } };

    [Fact]
    public async Task One_engine_per_tenant()
    {
        Assert.SkipUnless(Measuring, "Set ELSA_TRIAL_MEASURE=1.");
        var cluster = await TenantCluster.CreateAsync(postgres, Names[..1]);
        await using var replica = await TenantReplica.StartAsync(cluster);
        var added = 1;
        await ExerciseAsync(Names[0]);
        foreach (var step in Steps)
        {
            var watch = Stopwatch.StartNew();
            var from = added;
            for (; added < step; added++)
            {
                await cluster.AddAsync(Names[added]);
                await replica.Engines.ForAsync(Names[added], Ct);
                await ExerciseAsync(Names[added]);
            }

            await ReportAsync("per-tenant", step, step > from ? watch.Elapsed / (step - from) : null);
        }

        async Task ExerciseAsync(string tenant)
        {
            await replica.PublishAsync(tenant, "wait", Waiting());
            await replica.WaitForAsync(tenant, await replica.RunAsync(tenant, "wait"), WorkflowSubStatus.Suspended);
        }
    }

    [Fact]
    public async Task One_engine_that_picks_the_connection_by_tenant()
    {
        Assert.SkipUnless(Measuring, "Set ELSA_TRIAL_MEASURE=1.");
        var cluster = await TenantCluster.CreateAsync(postgres, Names[..2]);
        await using var host = TenantReplica.Host(cluster);
        var asked = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();

        string ConnectionFor(IServiceProvider services)
        {
            var tenant = services.GetRequiredService<ITenantAccessor>().TenantId;
            asked.AddOrUpdate(tenant ?? "<null>", 1, (_, n) => n + 1);
            return cluster.ConnectionString(string.IsNullOrEmpty(tenant) || tenant == "*" ? Names[0] : tenant);
        }

        void Reroute(IModule elsa)
        {
            elsa.UseWorkflowManagement(management => management.UseEntityFrameworkCore(ef =>
            {
                var original = ef.DbContextOptionsBuilder;
                ef.DbContextOptionsBuilder = (services, builder) =>
                {
                    original(services, builder);
                    builder.UseNpgsql(ConnectionFor(services));
                };
            }));
            elsa.UseWorkflowRuntime(runtime => runtime.UseEntityFrameworkCore(ef =>
            {
                var original = ef.DbContextOptionsBuilder;
                ef.DbContextOptionsBuilder = (services, builder) =>
                {
                    original(services, builder);
                    builder.UseNpgsql(ConnectionFor(services));
                };
            }));
        }

        var settings = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:elsa"] = cluster.ConnectionString(Names[0]), // the lock provider's one database
                ["Elsa:IdentityAuthority"] = "http://identity.test",
                ["Elsa:PlatformApiBaseUrl"] = "http://api.test",
                ["Identity:ElsaClient:ClientSecret"] = "test"
            }).Build();
        await using var engine = new ElsaEngine(host, settings, Reroute, services =>
        {
            services.AddHttpClient("newsroom-platform").ConfigurePrimaryHttpMessageHandler(() => new FakePlatform());
            services.AddSingleton<ILiveMessenger>(new RecordingMessenger());
        });
        try
        {
            await engine.StartAsync(Ct);
            await engine.RefreshTenantsAsync(Ct);
            var added = 1;
            await TryAsync(Names[0]);
            await TryAsync(Names[1]);
            output.WriteLine("connection asked for: " + string.Join(", ", asked.Select(a => $"{a.Key}×{a.Value}")));
            foreach (var tenant in Names[..2])
                await ShowRowsAsync(tenant);

            added = 2;
            foreach (var step in Steps.Where(s => s >= 2))
            {
                for (; added < step; added++)
                {
                    await cluster.AddAsync(Names[added]);
                    await engine.RefreshTenantsAsync(Ct);
                    await TryAsync(Names[added]);
                }

                await ReportAsync("shared", step, null);
            }
        }
        finally { await engine.StopAsync(CancellationToken.None); }

        async Task TryAsync(string tenant)
        {
            try
            {
                await engine.RunInTenantAsync(tenant, async (services, ct) =>
                {
                    var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
                    var definition = await publisher.NewAsync(cancellationToken: ct);
                    definition.DefinitionId = "same-id";
                    definition.Name = "marker-" + tenant;
                    definition.MaterializerName = "Json";
                    definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(Waiting());
                    var result = await publisher.PublishAsync(definition, ct);
                    return result.Succeeded;
                }, Ct);
            }
            catch (Exception exception)
            {
                output.WriteLine($"{tenant}: {exception.GetType().Name}: {exception.GetBaseException().Message}");
            }
        }

        async Task ShowRowsAsync(string tenant)
        {
            try
            {
                var rows = await cluster.QueryAsync(tenant,
                    "select coalesce(\"TenantId\",'<null>'), \"DefinitionId\", \"Name\" from elsa.\"WorkflowDefinitions\" order by 1,2");
                output.WriteLine($"database of {tenant}: " + string.Join("; ", rows.Select(r => $"{r[0]}/{r[1]}/{r[2]}")));
            }
            catch (PostgresException exception)
            {
                output.WriteLine($"database of {tenant}: {exception.MessageText}");
            }
        }
    }

    private async Task ReportAsync(string shape, int tenants, TimeSpan? startPerTenant)
    {
        await Task.Delay(3000, Ct);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        using var process = Process.GetCurrentProcess();
        await using var connection = new NpgsqlConnection(postgres.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var count = new NpgsqlCommand(
            "select count(*) from pg_stat_activity where datname like 't\\_tenant%'", connection);
        var connections = (long)(await count.ExecuteScalarAsync(Ct))!;
        output.WriteLine(
            $"{shape}; tenants={tenants}; managedMB={GC.GetTotalMemory(true) / 1048576.0:F1}; " +
            $"privateMB={process.PrivateMemorySize64 / 1048576.0:F1}; threads={process.Threads.Count}; " +
            $"pgConnections={connections}; addSeconds={startPerTenant?.TotalSeconds.ToString("F2") ?? "-"}");
    }
}
