using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>Runs work in Elsa as one tenant, whichever way the module holds its engines.</summary>
internal interface IElsaRunner
{
    Task<T> RunInTenantAsync<T>(string? tenantId,
        Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken);
}

/// <summary>The one tenant an engine of its own serves, and that tenant's database.</summary>
internal sealed record ElsaTenantDatabase(string TenantId, string ConnectionString);

/// <summary>The platform's tenant directory, narrowed to one tenant (still live: a suspension shows at once).</summary>
internal sealed class OneTenantDirectory(ITenantDirectory directory, string tenantId) : ITenantDirectory
{
    public IReadOnlyCollection<TenantInfo> All => Find(tenantId) is { } tenant ? [tenant] : [];

    public TenantInfo? Find(string id) =>
        string.Equals(id, tenantId, StringComparison.Ordinal) ? directory.Find(id) : null;

    public TenantInfo? FindByHost(string host) =>
        directory.FindByHost(host) is { } tenant ? Find(tenant.Id) : null;

    public Task NotifyChangedAsync(string id, CancellationToken ct) =>
        throw new NotSupportedException("An engine never changes the tenant directory.");
}

/// <summary>Why Elsa cannot serve a tenant. The message is safe to show: it names no server and no secret.</summary>
internal sealed class ElsaTenantUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// One Elsa engine per tenant, each in the <c>elsa</c> schema of that tenant's own database (setting
/// <c>Elsa:PerTenantDatabases</c>, off by default). Every engine has its own container, caches, scheduler and lock
/// provider, so nothing of one tenant is within another's reach, whatever Elsa caches or forgets to filter.
/// <para>
/// An engine starts when the host initializes its tenant (or on first use), and stops when
/// <see cref="ReconcileAsync"/> finds the tenant suspended, gone or moved to another database. PostgreSQL tenants only.
/// </para>
/// </summary>
internal sealed class ElsaTenantEngines : IElsaRunner, IHostedService, IAsyncDisposable
{
    public const string Setting = "Elsa:PerTenantDatabases";
    private const string MigrationLock = "migrate:elsa";

    private readonly IServiceProvider _host;
    private readonly IConfiguration _settings;
    private readonly ITenantDirectory _directory;
    private readonly TenantDatabases _databases;
    private readonly ILogger _logger;
    private readonly Func<ElsaTenantDatabase, ElsaEngine> _create;
    private readonly ConcurrentDictionary<string, Running> _engines = new(StringComparer.Ordinal);

    // One start or stop at a time: Elsa keeps some process-wide state while a container is built and started.
    private readonly SemaphoreSlim _change = new(1, 1);
    private bool _stopped;

    public ElsaTenantEngines(IServiceProvider host, IConfiguration settings,
        Func<ElsaTenantDatabase, ElsaEngine>? create = null)
    {
        _host = host;
        _settings = settings;
        _directory = host.GetRequiredService<ITenantDirectory>();
        _databases = host.GetRequiredService<TenantDatabases>();
        _logger = host.GetRequiredService<ILoggerFactory>().CreateLogger<ElsaTenantEngines>();
        _create = create ?? (database => new ElsaEngine(_host, _settings, database: database));
    }

    public static bool Enabled(IConfiguration settings) => settings.GetValue(Setting, false);

    /// <summary>The tenants that have a running engine now.</summary>
    public IReadOnlyCollection<string> RunningTenants => _engines.Keys.ToArray();

    /// <summary>What keeps a tenant from having Elsa, or null.</summary>
    public string? Problem(TenantInfo tenant) =>
        _databases.ProviderOf(tenant.DatabaseServer) == DatabaseProvider.PostgreSql
            ? null
            : $"Workflows need a PostgreSQL tenant database; tenant '{tenant.Id}' uses " +
              $"{_databases.ProviderOf(tenant.DatabaseServer)}.";

    /// <summary>The tenant's started engine; starts it (and migrates its database) when there is none.</summary>
    public async Task<ElsaEngine> ForAsync(string? tenantId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || _directory.Find(tenantId) is not { IsActive: true } tenant)
            throw new InvalidOperationException($"Elsa runs for active tenants only: '{tenantId}' is unknown or inactive.");
        if (Problem(tenant) is { } problem) throw new ElsaTenantUnavailableException(problem);

        var connection = _databases.ConnectionString(tenant);
        if (_engines.TryGetValue(tenant.Id, out var running) && running.Connection == connection) return running.Engine;

        await _change.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_engines.TryGetValue(tenant.Id, out running))
            {
                if (running.Connection == connection) return running.Engine;
                await StopAsync(tenant.Id, "its database changed", ct); // moved to another database
            }

            var engine = _create(new ElsaTenantDatabase(tenant.Id, connection));
            try
            {
                // Every replica starts its own engine; one at a time migrates the tenant's database.
                await using (await _databases.LockAsync(tenant, MigrationLock, ct))
                {
                    await engine.StartAsync(ct);
                    await engine.RefreshTenantsAsync(ct);
                    await engine.RunInTenantAsync(tenant.Id, async (services, token) =>
                    {
                        await services.GetRequiredService<ShippedWorkflowImporter>().ImportAsync(token);
                        return true;
                    }, ct);
                }
            }
            catch
            {
                await StopAndDisposeAsync(engine);
                throw;
            }

            _engines[tenant.Id] = new Running(engine, connection);
            _logger.LogInformation("Started the workflow engine of tenant {Tenant}.", tenant.Id);
            return engine;
        }
        finally { _change.Release(); }
    }

    public async Task<T> RunInTenantAsync<T>(string? tenantId,
        Func<IServiceProvider, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        var engine = await ForAsync(tenantId, cancellationToken);
        return await engine.RunInTenantAsync(tenantId, work, cancellationToken);
    }

    /// <summary>One request, in the engine of the tenant the host resolved.</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.RequestServices.GetService<ITenantContext>()?.Tenant is not { } tenant)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        ElsaEngine engine;
        try
        {
            engine = await ForAsync(tenant.Id, context.RequestAborted);
        }
        catch (ElsaTenantUnavailableException exception)
        {
            await Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Workflows are not set up for this tenant.").ExecuteAsync(context);
            return;
        }

        await engine.InvokeAsync(context);
    }

    /// <summary>
    /// Stops the engines of tenants that are no longer active or whose database changed. The platform tells a module of
    /// a new or re-activated tenant, not of a suspended one, so this looks.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        await _change.WaitAsync(ct);
        try
        {
            foreach (var (tenantId, running) in _engines.ToArray())
            {
                if (_directory.Find(tenantId) is not { IsActive: true } tenant)
                    await StopAsync(tenantId, "the tenant is suspended or gone", ct);
                else if (Problem(tenant) is not null || _databases.ConnectionString(tenant) != running.Connection)
                    await StopAsync(tenantId, "its database changed", ct);
            }
        }
        finally { _change.Release(); }
    }

    // The host's tenant initializers start the engines.
    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _change.WaitAsync(cancellationToken);
        try
        {
            _stopped = true;
            foreach (var tenantId in _engines.Keys.ToArray())
                await StopAsync(tenantId, "the module stops", cancellationToken);
        }
        finally { _change.Release(); }
    }

    // Holds _change.
    private async Task StopAsync(string tenantId, string why, CancellationToken ct)
    {
        if (!_engines.TryRemove(tenantId, out var running)) return;
        await StopAndDisposeAsync(running.Engine);
        _logger.LogInformation("Stopped the workflow engine of tenant {Tenant}: {Why}.", tenantId, why);
    }

    private async Task StopAndDisposeAsync(ElsaEngine engine)
    {
        try { await engine.StopAsync(CancellationToken.None); }
        catch (Exception exception) { _logger.LogWarning(exception, "A workflow engine did not stop cleanly."); }
        await engine.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped) await StopAsync(CancellationToken.None);
    }

    private sealed record Running(ElsaEngine Engine, string Connection);
}

/// <summary>The host runs this for every active tenant, and again for one added or re-activated later.</summary>
internal sealed class ElsaTenantEngineInitializer(ElsaTenantEngines engines, ILogger<ElsaTenantEngines> logger)
    : ITenantInitializer
{
    public async Task InitializeAsync(TenantInfo tenant, CancellationToken ct)
    {
        // Not a failure: a failed initializer is retried on every request, and this cannot get better by itself.
        if (engines.Problem(tenant) is { } problem)
        {
            logger.LogError("{Problem}", problem);
            return;
        }

        await engines.ForAsync(tenant.Id, ct);
    }
}
