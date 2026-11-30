using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>The tenant's record runs, their confirmed signals, their commands and the providers' declarations.</summary>
public sealed class ProviderStore(WorkflowEventsDbContext db, TimeProvider clock)
{
    public Task<RecordRunRow?> FindRunAsync(string instanceId, CancellationToken ct) =>
        db.Set<RecordRunRow>().AsNoTracking().FirstOrDefaultAsync(r => r.InstanceId == instanceId, ct);

    public async Task<IReadOnlyList<RecordRunRow>> RunsOfRecordAsync(string module, string recordType, string recordId,
        CancellationToken ct) =>
        await db.Set<RecordRunRow>().AsNoTracking()
            .Where(r => r.Module == module && r.RecordType == recordType && r.RecordId == recordId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);

    /// <summary>Adds the run's binding, or returns the one stored for the instance: the first one stands.</summary>
    public Task<RecordRunRow> AddRunAsync(RecordRunRow row, CancellationToken ct) =>
        AddOnceAsync(row, token => FindRunAsync(row.InstanceId, token), ct);

    /// <summary>Notes the record's version as its module said it. It only grows.</summary>
    public async Task SetRecordVersionAsync(string instanceId, long version, CancellationToken ct)
    {
        await db.Set<RecordRunRow>()
            .Where(r => r.InstanceId == instanceId && (r.RecordVersion == null || r.RecordVersion < version))
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.RecordVersion, version), ct);
    }

    public Task<RunSignalRow?> FindSignalAsync(string instanceId, string module, string occurrence, CancellationToken ct) =>
        db.Set<RunSignalRow>().AsNoTracking().FirstOrDefaultAsync(
            s => s.InstanceId == instanceId && s.Module == module && s.Occurrence == occurrence, ct);

    public Task<RunSignalRow> AddSignalAsync(RunSignalRow row, CancellationToken ct)
    {
        row.ReceivedAt = clock.GetUtcNow();
        return AddOnceAsync(row, token => FindSignalAsync(row.InstanceId, row.Module, row.Occurrence, token), ct);
    }

    /// <summary>
    /// Takes the oldest signal of this event that nothing took, for one activity instance; the one it already took when
    /// it runs again. Null when there is none.
    /// </summary>
    public async Task<RunSignalRow?> TakeSignalAsync(string instanceId, string module, string eventKey, int eventVersion,
        string activityInstanceId, CancellationToken ct)
    {
        while (true)
        {
            var row = await db.Set<RunSignalRow>()
                .Where(s => s.InstanceId == instanceId && s.Module == module && s.EventKey == eventKey &&
                            s.EventVersion == eventVersion && (s.ConsumedBy == null || s.ConsumedBy == activityInstanceId))
                .OrderByDescending(s => s.ConsumedBy != null)
                .ThenBy(s => s.ReceivedAt)
                .FirstOrDefaultAsync(ct);
            if (row is null || row.ConsumedBy == activityInstanceId) return row;
            row.ConsumedBy = activityInstanceId;
            row.ConsumedAt = clock.GetUtcNow();
            try
            {
                await db.SaveChangesAsync(ct);
                return row;
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear(); // another step took it
            }
        }
    }

    public Task<RunCommandRow?> FindCommandAsync(string commandId, CancellationToken ct) =>
        db.Set<RunCommandRow>().AsNoTracking().FirstOrDefaultAsync(c => c.CommandId == commandId, ct);

    /// <summary>Stores the command before it is sent, or returns the one stored under its id: the first one stands.</summary>
    public Task<RunCommandRow> AddCommandAsync(RunCommandRow row, CancellationToken ct)
    {
        row.CreatedAt = clock.GetUtcNow();
        return AddOnceAsync(row, token => FindCommandAsync(row.CommandId, token), ct);
    }

    public async Task<IReadOnlyList<ProviderDeclarationRow>> DeclarationsAsync(CancellationToken ct) =>
        await db.Set<ProviderDeclarationRow>().AsNoTracking().ToListAsync(ct);

    /// <summary>Adds or brings up to date. Nothing is removed: a workflow may still use it.</summary>
    public async Task SaveDeclarationsAsync(IReadOnlyCollection<ProviderDeclarationRow> seen, CancellationToken ct)
    {
        var stored = await db.Set<ProviderDeclarationRow>().ToListAsync(ct);
        var changed = false;
        foreach (var row in seen)
        {
            var existing = stored.FirstOrDefault(s =>
                s.Module == row.Module && s.Kind == row.Kind && s.Key == row.Key && s.Version == row.Version);
            if (existing is null)
            {
                row.SeenAt = clock.GetUtcNow();
                db.Add(row);
                changed = true;
            }
            else if (existing.Declaration != row.Declaration || existing.Domain != row.Domain)
            {
                existing.Declaration = row.Declaration;
                existing.Domain = row.Domain;
                existing.SeenAt = clock.GetUtcNow();
                changed = true;
            }
        }

        if (!changed) return;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // another replica saved them; the next round compares again
        }
    }

    private async Task<T> AddOnceAsync<T>(T row, Func<CancellationToken, Task<T?>> find, CancellationToken ct)
        where T : class
    {
        if (await find(ct) is { } existing) return existing;
        db.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            if (await find(ct) is { } added) return added; // another replica
            throw;
        }
    }
}

/// <summary>The store as the engine's container reaches it, like <see cref="Runs.IRunBindings"/>.</summary>
public interface IProviderBoard
{
    Task<T> InStoreAsync<T>(string tenantId, Func<ProviderStore, CancellationToken, Task<T>> work, CancellationToken ct);
}

internal sealed class HostProviderBoard(IServiceProvider module) : IProviderBoard
{
    public async Task<T> InStoreAsync<T>(string tenantId, Func<ProviderStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<ProviderStore>(), ct);
    }
}

internal static class ProviderBoardExtensions
{
    public static Task<RecordRunRow?> FindRunAsync(this IProviderBoard board, string tenantId, string instanceId,
        CancellationToken ct) =>
        board.InStoreAsync(tenantId, (store, token) => store.FindRunAsync(instanceId, token), ct);
}
