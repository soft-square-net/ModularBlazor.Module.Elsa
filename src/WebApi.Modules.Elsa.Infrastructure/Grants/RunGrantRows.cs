using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>
/// One "Grant permission" step of a run, as long as the run lasts (table <c>workflow_grants</c> in the tenant's
/// database): what it grants, to whom, and who holds it now in which shift. The grants themselves are the host's, all of
/// a run's under one source (<see cref="RunGrants.Source"/>).
/// </summary>
public sealed class RunGrantRow : ITenantOwned
{
    /// <summary>One per step of a run: running the step again changes this row.</summary>
    public string Id { get; set; } = "";

    public string TenantId { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string Permission { get; set; } = "";

    /// <summary>The user named in the step; null for the step's assignee.</summary>
    public string? UserId { get; set; }

    /// <summary>Who the permission is for now; null while nobody has the work.</summary>
    public string? HolderId { get; set; }

    /// <summary>
    /// The shift the holder's grant lasts for: the first one they are seen in. When it ends, nothing more is granted to
    /// them; only another holder starts over.
    /// </summary>
    public int? ShiftId { get; set; }

    // What the step is about, so that an event finds it without asking the engine.
    public int PostId { get; set; }
    public Guid ProjectId { get; set; }
    public Guid? ContentId { get; set; }
    public Guid? UnitId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>The tenant's grant steps.</summary>
public sealed class RunGrantStore(WorkflowEventsDbContext db)
{
    public async Task<IReadOnlyList<RunGrantRow>> OfRunAsync(string instanceId, CancellationToken ct) =>
        await db.Set<RunGrantRow>().AsNoTracking().Where(r => r.InstanceId == instanceId).OrderBy(r => r.Id).ToListAsync(ct);

    public async Task<IReadOnlyList<RunGrantRow>> AllAsync(CancellationToken ct) =>
        await db.Set<RunGrantRow>().AsNoTracking().OrderBy(r => r.InstanceId).ToListAsync(ct);

    /// <summary>Adds the step's row or changes it. The holder and their shift stay unless the step now says otherwise.</summary>
    public async Task SetAsync(RunGrantRow row, CancellationToken ct)
    {
        if (await db.Set<RunGrantRow>().FirstOrDefaultAsync(r => r.Id == row.Id, ct) is not { } stored)
        {
            db.Add(row);
        }
        else if (stored.Permission != row.Permission || stored.UserId != row.UserId)
        {
            stored.Permission = row.Permission;
            stored.UserId = row.UserId;
            stored.HolderId = null;
            stored.ShiftId = null;
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>Stores who holds each step's grant, and where its work is.</summary>
    public async Task SaveHoldersAsync(IReadOnlyCollection<RunGrantRow> rows, CancellationToken ct)
    {
        db.UpdateRange(rows);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
    }

    public Task DeleteRunAsync(string instanceId, CancellationToken ct) =>
        db.Set<RunGrantRow>().Where(r => r.InstanceId == instanceId).ExecuteDeleteAsync(ct);
}

/// <summary>The grant steps and the host's grants and permissions, as the engine's container reaches them.</summary>
public interface IRunGrantHost
{
    Task<T> InStoreAsync<T>(string tenantId, Func<RunGrantStore, CancellationToken, Task<T>> work, CancellationToken ct);

    Task<T> InGrantsAsync<T>(string tenantId, Func<IGrantStore, CancellationToken, Task<T>> work, CancellationToken ct);

    /// <summary>Every declared permission; null when the host offers no catalog.</summary>
    Task<IReadOnlyList<ModulePermissionSet>?> CatalogAsync(string tenantId, CancellationToken ct);
}

internal sealed class HostRunGrants(IServiceProvider module) : IRunGrantHost
{
    public async Task<T> InStoreAsync<T>(string tenantId, Func<RunGrantStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<RunGrantStore>(), ct);
    }

    public async Task<T> InGrantsAsync<T>(string tenantId, Func<IGrantStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<IGrantStore>(), ct);
    }

    public async Task<IReadOnlyList<ModulePermissionSet>?> CatalogAsync(string tenantId, CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return scope.ServiceProvider.GetService<IPermissionCatalog>() is { } catalog ? await catalog.ListAsync(ct) : null;
    }
}
