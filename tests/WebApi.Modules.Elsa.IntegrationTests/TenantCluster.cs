using System.Diagnostics;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>A tenant directory that tests change while engines run.</summary>
internal sealed class LiveDirectory : ITenantDirectory
{
    private volatile TenantInfo[] _all = [];

    public IReadOnlyCollection<TenantInfo> All => _all;
    public TenantInfo? Find(string id) => _all.FirstOrDefault(t => t.Id == id);
    public TenantInfo? FindByHost(string host) => null;
    public Task NotifyChangedAsync(string tenantId, CancellationToken ct) => Task.CompletedTask;

    public void Put(TenantInfo tenant) => _all = [.. _all.Where(t => t.Id != tenant.Id), tenant];

    public void SetStatus(string id, TenantStatus status) => Put(Find(id)! with { Status = status });
}

/// <summary>Tenants, each with a database of its own on the test server.</summary>
internal sealed class TenantCluster
{
    private const string ServerName = "pg";
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];

    private TenantCluster(PostgresServer postgres)
    {
        Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ServerName}"] = postgres.ConnectionString,
            [$"ConnectionStrings:mssql"] = "Server=nowhere;Database=x",
            [$"DatabaseServers:mssql:Provider"] = "SqlServer"
        }).Build();
        Databases = new TenantDatabases(Configuration);
    }

    public IConfiguration Configuration { get; }
    public TenantDatabases Databases { get; }
    public LiveDirectory Directory { get; } = new();

    public static async Task<TenantCluster> CreateAsync(PostgresServer postgres, params string[] tenants)
    {
        var cluster = new TenantCluster(postgres);
        foreach (var tenant in tenants) await cluster.AddAsync(tenant);
        return cluster;
    }

    public async Task<TenantInfo> AddAsync(string id)
    {
        var tenant = new TenantInfo(id, id, TenantStatus.Active, [], ServerName, $"t_{id}_{_suffix}");
        await Databases.EnsureDatabaseAsync(tenant, TestContext.Current.CancellationToken);
        Directory.Put(tenant);
        return tenant;
    }

    public string ConnectionString(string tenant) => Databases.ConnectionString(Directory.Find(tenant)!);

    public async Task<List<object?[]>> QueryAsync(string tenant, string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString(tenant));
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var rows = new List<object?[]>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }
}

/// <summary>One replica of the per-tenant module: its engines over the cluster's databases.</summary>
internal sealed class TenantReplica : IAsyncDisposable
{
    private readonly ServiceProvider _host;
    private bool _disposed;

    private TenantReplica(ServiceProvider host, ElsaTenantEngines engines, TenantCluster cluster)
    {
        _host = host;
        Engines = engines;
        Cluster = cluster;
    }

    public ElsaTenantEngines Engines { get; }
    public TenantCluster Cluster { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static ServiceProvider Host(TenantCluster cluster, Action<IServiceCollection>? configureHost = null)
    {
        var host = new ServiceCollection();
        host.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning).AddSimpleConsole());
        host.AddSingleton<ITenantDirectory>(cluster.Directory);
        host.AddSingleton(cluster.Databases);
        host.AddSingleton<IWebHostEnvironment, TestEnvironment>();
        host.AddSingleton<IHostEnvironment>(provider => provider.GetRequiredService<IWebHostEnvironment>());
        host.AddSingleton(new DiagnosticListener("tests"));
        host.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        // The module's own tables, in the database of the scope's tenant.
        host.AddDecisionTables(services =>
            cluster.Databases.ConnectionString(services.GetRequiredService<ITenantContext>().Tenant!));
        configureHost?.Invoke(host);
        return host.BuildServiceProvider();
    }

    public static IConfiguration Settings(string? shippedFolder = null,
        IReadOnlyDictionary<string, string?>? overrides = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Elsa:PerTenantDatabases"] = "true",
            ["Elsa:ShippedWorkflows"] = shippedFolder,
            ["Elsa:IdentityAuthority"] = "http://identity.test",
            ["Elsa:PlatformApiBaseUrl"] = "http://api.test",
            ["Identity:ElsaClient:ClientSecret"] = "test",
            ["Elsa:Newsroom:TimerSweepGrace"] = "00:00:00"
        }).AddInMemoryCollection(overrides ?? new Dictionary<string, string?>()).Build();

    /// <summary>Starts a replica and, as the host does, initializes every active tenant.</summary>
    public static async Task<TenantReplica> StartAsync(TenantCluster cluster, string? shippedFolder = null,
        IReadOnlyDictionary<string, string?>? overrides = null, Action<IServiceCollection>? configureServices = null,
        Action<IServiceCollection>? configureHost = null)
    {
        var host = Host(cluster, configureHost);
        var settings = Settings(shippedFolder, overrides);
        var engines = new ElsaTenantEngines(host, settings, database => new ElsaEngine(host, settings,
            configureServices: services =>
            {
                services.AddHttpClient("newsroom-platform").ConfigurePrimaryHttpMessageHandler(() => new FakePlatform());
                services.AddSingleton<ILiveMessenger>(new RecordingMessenger());
                configureServices?.Invoke(services);
            }, database: database));
        var replica = new TenantReplica(host, engines, cluster);
        foreach (var tenant in cluster.Directory.All.Where(t => t.IsActive))
        {
            await replica.MigrateAsync(tenant.Id);
            await engines.ForAsync(tenant.Id, Ct);
        }

        return replica;
    }

    /// <summary>As the host's initializers do before the engine's: the module's own tables.</summary>
    public async Task MigrateAsync(string tenant)
    {
        // One replica at a time, as the host migrates a tenant.
        await using var turn = await Cluster.Databases.LockAsync(Cluster.Directory.Find(tenant)!, "migrate:tables", Ct);
        await using var scope = _host.CreateTenantScope(tenant);
        await scope.ServiceProvider.GetRequiredService<WorkflowEventsDbContext>().Database.MigrateAsync(Ct);
    }

    public Task<T> InAsync<T>(string tenant, Func<IServiceProvider, CancellationToken, Task<T>> work) =>
        Engines.RunInTenantAsync(tenant, work, Ct);

    public Task PublishAsync(string tenant, string definitionId, IActivity root) =>
        InAsync(tenant, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = definitionId;
            definition.Name = definitionId;
            definition.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(root);
            var result = await publisher.PublishAsync(definition, ct);
            result.Succeeded.ShouldBeTrue(string.Join("; ", result.ValidationErrors.Select(e => e.Message)));
            return true;
        });

    public Task<string> RunAsync(string tenant, string definitionId, string? instanceId = null) =>
        InAsync(tenant, async (services, ct) =>
        {
            var client = instanceId is null
                ? await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(ct)
                : await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId, ct);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(definitionId, VersionOptions.Published)
            }, ct);
            return client.WorkflowInstanceId;
        });

    public Task PublishEventAsync(string tenant, string name) =>
        InAsync(tenant, async (services, ct) =>
        {
            await services.GetRequiredService<IEventPublisher>().PublishAsync(name, cancellationToken: ct);
            return true;
        });

    public Task<WorkflowInstance?> InstanceAsync(string tenant, string id) =>
        InAsync(tenant, async (services, ct) =>
            await services.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }, ct));

    public Task<List<ActivityExecutionRecord>> ExecutionsAsync(string tenant, string instanceId) =>
        InAsync(tenant, async (services, ct) =>
            (await services.GetRequiredService<IActivityExecutionStore>()
                .FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = instanceId }, ct)).ToList());

    public async Task<WorkflowInstance> WaitForAsync(
        string tenant, string id, WorkflowSubStatus status, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var instance = await InstanceAsync(tenant, id);
            if (instance?.SubStatus == status) return instance;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"Instance {id} of {tenant} did not become {status}: {instance?.SubStatus} " +
                    string.Join("|", instance?.WorkflowState.Incidents.Select(x => x.Message) ?? []));
            await Task.Delay(200, Ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await Engines.StopAsync(CancellationToken.None);
        await Engines.DisposeAsync();
        await _host.DisposeAsync();
    }
}
