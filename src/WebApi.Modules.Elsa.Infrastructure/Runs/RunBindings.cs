using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>
/// What a run works on, as the engine decided when it started it (table <c>workflow_runs</c> in the tenant's database).
/// It is the only place a run's post and press come from: not an activity's input, not a variable, nothing a workflow's
/// author or Elsa's API can change. A run without a row cannot send a command.
/// </summary>
public sealed class RunBindingRow : ITenantOwned
{
    public string InstanceId { get; set; } = "";
    public string TenantId { get; set; } = "";

    /// <summary>The post's main run, whose id Content stores on the post and every command carries. A content's run
    /// names its parent's.</summary>
    public string RootInstanceId { get; set; } = "";

    public Guid ProjectId { get; set; }
    public int PostId { get; set; }

    /// <summary>The post's press, as Content said it at the start: the run's own press label.</summary>
    public string PressId { get; set; } = "";

    /// <summary>The Section the post is produced in.</summary>
    public Guid SectionId { get; set; }

    /// <summary>The one content a content's run works on; null for the post's main run.</summary>
    public Guid? ContentId { get; set; }

    public string DefinitionId { get; set; } = "";

    /// <summary>When the whole post is due (fixed at approval); no task is due later.</summary>
    public DateTimeOffset? EndsAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The tenant's run bindings. A binding is written once and never changed.</summary>
public sealed class RunBindingStore(WorkflowEventsDbContext db)
{
    public Task<RunBindingRow?> FindAsync(string instanceId, CancellationToken ct) =>
        db.Set<RunBindingRow>().AsNoTracking().FirstOrDefaultAsync(r => r.InstanceId == instanceId, ct);

    public async Task<IReadOnlyDictionary<string, string>> PressesAsync(IReadOnlyCollection<string> instanceIds,
        CancellationToken ct) =>
        await db.Set<RunBindingRow>().AsNoTracking().Where(r => instanceIds.Contains(r.InstanceId))
            .ToDictionaryAsync(r => r.InstanceId, r => r.PressId, ct);

    /// <summary>
    /// The newest post runs (a content's run is left out), optionally of one Section and of some presses only. One more
    /// than <paramref name="take"/> may come back, so the caller can tell that there are more.
    /// </summary>
    public async Task<IReadOnlyList<RunBindingRow>> PostRunsAsync(Guid? sectionId, IReadOnlyCollection<string>? presses,
        int take, CancellationToken ct)
    {
        var query = db.Set<RunBindingRow>().AsNoTracking().Where(r => r.ContentId == null);
        if (sectionId is { } section) query = query.Where(r => r.SectionId == section);
        if (presses is not null) query = query.Where(r => presses.Contains(r.PressId));
        return await query.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.InstanceId).Take(take).ToListAsync(ct);
    }

    /// <summary>Adds the binding, or returns the one already stored for the instance: the first one stands.</summary>
    public async Task<RunBindingRow> AddAsync(RunBindingRow row, CancellationToken ct)
    {
        if (await FindAsync(row.InstanceId, ct) is { } existing) return existing;
        db.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await FindAsync(row.InstanceId, ct) is { } added) return added; // another replica
            throw;
        }
    }
}

/// <summary>The bindings as the engine's container reaches them, like <see cref="Decisions.IDecisionBoard"/>.</summary>
public interface IRunBindings
{
    Task<T> InStoreAsync<T>(string tenantId, Func<RunBindingStore, CancellationToken, Task<T>> work, CancellationToken ct);
}

internal sealed class HostRunBindings(IServiceProvider module) : IRunBindings
{
    public async Task<T> InStoreAsync<T>(string tenantId, Func<RunBindingStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<RunBindingStore>(), ct);
    }
}

internal static class RunBindingExtensions
{
    public static Task<RunBindingRow?> FindAsync(this IRunBindings bindings, string tenantId, string instanceId,
        CancellationToken ct) =>
        bindings.InStoreAsync(tenantId, (store, token) => store.FindAsync(instanceId, token), ct);
}
