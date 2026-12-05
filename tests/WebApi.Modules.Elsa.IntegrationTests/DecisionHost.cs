using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>What the module's container holds for decision tasks, with the platform's part of it faked.</summary>
internal static class DecisionHost
{
    public static IServiceCollection AddDecisionTables(this IServiceCollection host, string database) =>
        host.AddDecisionTables(_ => database);

    /// <param name="database">The connection string of the scope's tenant.</param>
    public static IServiceCollection AddDecisionTables(this IServiceCollection host, Func<IServiceProvider, string> database)
    {
        host.AddScoped<ScopeTenant>();
        host.AddScoped<ITenantContext>(services => services.GetRequiredService<ScopeTenant>());
        host.AddScoped<ITenantScopeInitializer>(services => services.GetRequiredService<ScopeTenant>());
        host.AddDbContext<WorkflowEventsDbContext>((services, options) => options.UseNpgsql(database(services)));
        host.AddScoped<IIntegrationEvents, OutboxEvents>();
        host.AddSingleton(TimeProvider.System);
        host.AddScoped<DecisionStore>();
        host.AddScoped<RunBindingStore>();
        host.AddScoped<soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants.RunGrantStore>();
        host.AddScoped<ProviderStore>();
        host.AddScoped<soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems.ProblemStore>();
        return host;
    }
}

internal sealed class ScopeTenant : ITenantContext, ITenantScopeInitializer
{
    public TenantInfo? Tenant { get; private set; }
    public string? ResolvedBy { get; private set; }

    public void Use(TenantInfo tenant, string resolvedBy)
    {
        Tenant = tenant;
        ResolvedBy = resolvedBy;
    }
}

/// <summary>As the platform's: an event is an outbox row, saved with the change it describes or not at all.</summary>
internal sealed class OutboxEvents(WorkflowEventsDbContext db, ITenantContext tenant) : IIntegrationEvents
{
    public IntegrationEnvelope Publish(string type, object data, string subject, string? unitPath = null, string? orgId = null)
    {
        var envelope = new IntegrationEnvelope(Guid.NewGuid(), type, tenant.TenantId!, subject, DateTimeOffset.UtcNow,
            "elsa", "test", JsonSerializer.SerializeToElement(data, JsonSerializerOptions.Web));
        db.Add(new OutboxMessage
        {
            Id = envelope.Id,
            Type = type,
            TenantId = envelope.TenantId,
            Envelope = JsonSerializer.Serialize(envelope, JsonSerializerOptions.Web),
            OccurredAt = envelope.OccurredAt
        });
        return envelope;
    }
}

/// <summary>The tenant's grants, as a test sets them.</summary>
internal sealed class FakeGrants : IGrantStore
{
    private readonly ConcurrentBag<AccessGrant> _grants = [];

    /// <summary>A grant a shift wrote, from an hour ago until <paramref name="until"/>.</summary>
    public void OnShift(string user, Guid unit, string permission, DateTimeOffset? until = null) =>
        Add(user, permission, Scope(unit), GrantSources.Shift("1"), until ?? DateTimeOffset.UtcNow.AddHours(1));

    public void Standing(string user, Guid unit, string permission) =>
        Add(user, permission, Scope(unit), GrantSources.Standing, null);

    public void InScope(string user, string scope, string permission) =>
        Add(user, permission, scope, GrantSources.Standing, null);

    /// <summary>Takes back everything the user holds.</summary>
    public void Remove(string user)
    {
        var kept = _grants.Where(g => g.UserId != user).ToList();
        _grants.Clear();
        foreach (var grant in kept) _grants.Add(grant);
    }

    /// <summary>
    /// A unit's scope as Shifts writes it (Organization's <c>UnitScopes.Of</c>): 32 hex digits, no dashes. Never built
    /// from the text a question is asked with, so that the two have to meet on their own.
    /// </summary>
    private static string Scope(Guid unit) => $"unit:{unit:N}";

    private void Add(string user, string permission, string scope, string source, DateTimeOffset? until) =>
        _grants.Add(new AccessGrant(Guid.NewGuid(), Tenants.A, user, permission, scope, DateTimeOffset.UtcNow.AddHours(-1),
            until, source, DateTimeOffset.UtcNow, null));

    public Task<IReadOnlyList<AccessGrant>> ListAsync(string? userId = null, string? source = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<AccessGrant>>(_grants
            .Where(g => (userId is null || g.UserId == userId) && (source is null || g.Source == source)).ToList());

    public Task<AccessGrant> AddAsync(NewGrant grant, string source = GrantSources.Standing, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<bool> RevokeAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<int> EndAsync(string userId, string source, DateTimeOffset at, CancellationToken ct = default) =>
        throw new NotSupportedException();

    private readonly Lock _writing = new();
    private int _replacements;

    /// <summary>How often a source was replaced.</summary>
    public int Replacements => _replacements;

    public Task ReplaceSourceAsync(string source, IReadOnlyCollection<NewGrant> grants, CancellationToken ct = default)
    {
        lock (_writing)
        {
            var kept = _grants.Where(g => g.Source != source).ToList();
            _grants.Clear();
            foreach (var grant in kept) _grants.Add(grant);
            foreach (var grant in grants)
                _grants.Add(new AccessGrant(Guid.NewGuid(), Tenants.A, grant.UserId, grant.Permission, grant.Scope,
                    grant.ValidFrom, grant.ValidTo, source, DateTimeOffset.UtcNow, null));
            _replacements++;
        }

        return Task.CompletedTask;
    }
}

/// <summary>The record's module, which says who may see which run.</summary>
internal sealed class FakeRunRecords : IRunRecordAccess
{
    public HashSet<(string Record, string Run)> Visible { get; } = [];
    public ConcurrentQueue<string> Asked { get; } = new();

    public Task<bool> MayViewRunAsync(RunRecordRef record, string runId, CancellationToken ct = default)
    {
        var name = $"{record.Module}:{record.Type}:{record.Id}";
        Asked.Enqueue(name);
        return Task.FromResult(Visible.Contains((name, runId)));
    }
}
