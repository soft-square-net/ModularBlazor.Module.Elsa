using System.Collections.Concurrent;
using Elsa.Common;
using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>Holds Elsa's activation of a tenant open, so that a test can cancel a caller while it runs.</summary>
internal sealed class ActivationGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closed;

    public Task Entered => _entered.Task;
    public void Close() => _closed = true;
    public void Open() => _open.TrySetResult();

    public async Task PassAsync(CancellationToken ct)
    {
        if (!_closed) return;
        _entered.TrySetResult();
        await _open.Task.WaitAsync(ct);
    }
}

/// <summary>A start-up task of Elsa's, run for each tenant it activates: before the ones registered after it.</summary>
internal sealed class GateStartupTask(ActivationGate gate) : IStartupTask
{
    public Task ExecuteAsync(CancellationToken cancellationToken) => gate.PassAsync(cancellationToken);
}

/// <summary>The tenants whose activation ran to the end: this task is registered after Elsa's own.</summary>
internal sealed class ActivatedTenants
{
    public ConcurrentBag<string> Ids { get; } = [];
}

internal sealed class LastStartupTask(ActivatedTenants activated, ITenantAccessor tenant) : IStartupTask
{
    public Task ExecuteAsync(CancellationToken cancellationToken)
    {
        activated.Ids.Add(tenant.TenantId!);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The platform cancels the token of a module's hosted start after a few seconds, and a request may be given up while
/// Elsa activates a new tenant. Elsa only logs a cancelled activation and never repeats it: the tenant would then have
/// no activities until a restart. So no caller's token may reach it.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class EngineStartRuns(PostgresServer postgres)
{
    private const string Acme = "acme";
    private const string Globex = "globex";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_start_the_caller_gives_up_on_still_finishes_and_the_shipped_workflows_import()
    {
        await using var world = await World.CreateAsync(postgres);
        world.Gate.Close();
        using var hostTimeout = new CancellationTokenSource();

        var start = world.Engine.StartAsync(hostTimeout.Token);
        await world.Gate.Entered.WaitAsync(Soon, Ct);
        await hostTimeout.CancelAsync();
        await ((Task)start.WaitAsync(Soon, Ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        world.Gate.Open();

        await world.ImportAsync(Acme);
    }

    [Fact]
    public async Task The_hosted_service_does_not_hold_up_the_host_and_ignores_the_hosts_start_timeout()
    {
        await using var world = await World.CreateAsync(postgres);
        world.Gate.Close();
        IHostedService service = new ElsaEngineService(world.Engine);
        using var hostTimeout = new CancellationTokenSource();

        await service.StartAsync(hostTimeout.Token).WaitAsync(Soon, Ct);
        await world.Gate.Entered.WaitAsync(Soon, Ct);
        await hostTimeout.CancelAsync(); // what the platform does when the module's services take too long
        world.Gate.Open();

        await world.ImportAsync(Acme);
    }

    [Fact]
    public async Task A_request_given_up_while_a_new_tenant_is_activated_still_activates_it_completely()
    {
        await using var world = await World.CreateAsync(postgres);
        await world.Engine.StartAsync(Ct);
        await world.Engine.RefreshTenantsAsync(Ct);
        world.Activated.Ids.ShouldContain(Acme);

        world.Directory.Put(World.Tenant(Globex));
        world.Gate.Close();
        using var request = new CancellationTokenSource();
        var refresh = world.Engine.RefreshTenantsAsync(request.Token);
        await world.Gate.Entered.WaitAsync(Soon, Ct);
        await request.CancelAsync();
        await ((Task)refresh.WaitAsync(Soon, Ct)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        world.Gate.Open();

        await world.Engine.RefreshTenantsAsync(Ct).WaitAsync(Soon, Ct); // as the host's retry does

        world.Activated.Ids.ShouldContain(Globex);
    }

    [Fact]
    public async Task Stopping_an_engine_that_is_still_starting_cancels_the_start()
    {
        await using var world = await World.CreateAsync(postgres);
        world.Gate.Close();
        var start = world.Engine.StartAsync(Ct);
        await world.Gate.Entered.WaitAsync(Soon, Ct);

        await world.Engine.StopAsync(Ct).WaitAsync(Soon, Ct);

        await Should.ThrowAsync<OperationCanceledException>(() => start.WaitAsync(Soon, Ct));
        await Should.ThrowAsync<OperationCanceledException>(() => world.Engine.RefreshTenantsAsync(Ct));
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly ServiceProvider _host;

        private World(ServiceProvider host, ElsaEngine engine, ActivationGate gate, ActivatedTenants activated,
            LiveDirectory directory)
        {
            Activated = activated;
            _host = host;
            Engine = engine;
            Gate = gate;
            Directory = directory;
        }

        public ElsaEngine Engine { get; }
        public ActivationGate Gate { get; }
        public ActivatedTenants Activated { get; }
        public LiveDirectory Directory { get; }

        public static TenantInfo Tenant(string id) => new(id, id, TenantStatus.Active, [], "server", "db");

        /// <summary>An engine over an empty database, not started yet.</summary>
        public static async Task<World> CreateAsync(PostgresServer postgres)
        {
            var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:elsa"] = await postgres.NewDatabaseAsync(Ct),
                ["Elsa:IdentityAuthority"] = "http://identity.test",
                ["Elsa:PlatformApiBaseUrl"] = "http://api.test",
                ["Identity:ElsaClient:ClientSecret"] = "test"
            }).Build();
            var directory = new LiveDirectory();
            directory.Put(Tenant(Acme));
            var host = new ServiceCollection();
            host.AddLogging();
            host.AddSingleton<ITenantDirectory>(directory);
            host.AddSingleton<IWebHostEnvironment, TestEnvironment>();
            host.AddSingleton<IHostEnvironment>(p => p.GetRequiredService<IWebHostEnvironment>());
            host.AddSingleton(new System.Diagnostics.DiagnosticListener("tests"));
            host.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            var provider = host.BuildServiceProvider();
            var gate = new ActivationGate();
            var activated = new ActivatedTenants();
            var engine = new ElsaEngine(provider, settings,
                configureElsa: elsa => elsa.Services.AddSingleton(gate).AddStartupTask<GateStartupTask>(),
                configureServices: services =>
                {
                    services.AddHttpClient("newsroom-platform").ConfigurePrimaryHttpMessageHandler(() => new FakePlatform());
                    services.AddSingleton<ILiveMessenger>(new RecordingMessenger());
                    services.AddSingleton(activated).AddStartupTask<LastStartupTask>();
                });
            return new World(provider, engine, gate, activated, directory);
        }

        public async Task ImportAsync(string tenant)
        {
            var results = await Engine.RunInTenantAsync(tenant, (services, ct) =>
                services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(ct), Ct).WaitAsync(Soon, Ct);
            results.ShouldNotBeEmpty();
            results.ShouldAllBe(r => r.Outcome != ShippedImportOutcome.Refused);
        }

        public async ValueTask DisposeAsync()
        {
            Gate.Open();
            await Engine.StopAsync(CancellationToken.None);
            await Engine.DisposeAsync();
            await _host.DisposeAsync();
        }
    }
}
