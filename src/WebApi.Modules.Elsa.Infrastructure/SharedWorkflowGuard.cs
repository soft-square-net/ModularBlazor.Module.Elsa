using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Common.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>A tenant tried to write a definition that is not its own.</summary>
internal sealed class SharedWorkflowException(string message) : InvalidOperationException(message);

/// <summary>
/// In the database all tenants share, keeps a tenant's writes to its own definitions. Elsa stores a workflow written in
/// code once, as <c>TenantId = '*'</c>, and its tenant filter shows those rows to every tenant, for writing as for
/// reading: publishing, retracting or deleting under such an id changed what every tenant runs, and a new version took
/// the '*' of the row it was copied from, so every tenant ran it.
/// <para>
/// The guard is on Elsa's definition store, which everything that writes a definition goes through (Elsa's API, its
/// publisher, importer and manager, and whatever a later Elsa builds on them). A tenant may write a definition when it
/// is the tenant's own, under a definition id and a row id that no shared row has. Only Elsa's populator, which copies
/// the code into the shared rows, writes those. The manager is guarded as well: before it deletes from the store, its
/// notifications already delete the tenant's runs of the definition.
/// </para>
/// <para>Not used for a tenant's own database, where a '*' row reaches that tenant only.</para>
/// </summary>
internal static class SharedWorkflowGuard
{
    public static void Protect(IServiceCollection services)
    {
        services.AddScoped<RegistryWrite>();
        Decorate<IWorkflowDefinitionStore>(services, (provider, inner) => new GuardedDefinitionStore(inner,
            provider.GetRequiredService<RegistryWrite>(), provider.GetRequiredService<ITenantAccessor>()));
        Decorate<IWorkflowDefinitionManager>(services, (provider, inner) => new GuardedDefinitionManager(inner,
            provider.GetRequiredService<IWorkflowDefinitionStore>()));
        Decorate<IWorkflowDefinitionStorePopulator>(services, (provider, inner) => new RegistryPopulator(inner,
            provider.GetRequiredService<RegistryWrite>()));
    }

    /// <summary>In front of Elsa's endpoints: a refused write answers 403.</summary>
    public static async Task AnswerRefusalsAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context); }
        catch (SharedWorkflowException refused) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(
                new { status = 403, title = "A shared workflow is read-only.", detail = refused.Message },
                (JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
        }
    }

    // Puts the wrapper where Elsa's own registration was, with the same lifetime. Elsa's registration, with whatever
    // it wraps itself (a caching store), stays what the wrapper calls.
    internal static void Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, T> wrap) where T : class
    {
        var original = services.LastOrDefault(s => s.ServiceType == typeof(T) && !s.IsKeyedService)
            ?? throw new InvalidOperationException($"Elsa did not register {typeof(T).Name}; its workflows cannot be guarded.");
        T Create(IServiceProvider provider) => (T)(original.ImplementationInstance
            ?? original.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, original.ImplementationType!));
        services[services.IndexOf(original)] =
            ServiceDescriptor.Describe(typeof(T), provider => wrap(provider, Create(provider)), original.Lifetime);
    }

    internal static SharedWorkflowException Shared(string definitionId) => new(
        $"'{definitionId}' is a workflow written in code, which every tenant of this installation shares: it is " +
        "read-only. To change it, copy it under a new definition id.");

    internal static bool IsShared(WorkflowDefinition definition) => definition.TenantId == Tenant.AgnosticTenantId;
}

/// <summary>Set, in a scope, while Elsa's populator writes there.</summary>
internal sealed class RegistryWrite
{
    public bool Active { get; set; }
}

internal sealed class RegistryPopulator(IWorkflowDefinitionStorePopulator inner, RegistryWrite write)
    : IWorkflowDefinitionStorePopulator
{
    public Task<IEnumerable<WorkflowDefinition>> PopulateStoreAsync(CancellationToken cancellationToken = default) =>
        WriteAsync(() => inner.PopulateStoreAsync(cancellationToken));

    public Task<IEnumerable<WorkflowDefinition>> PopulateStoreAsync(bool indexTriggers,
        CancellationToken cancellationToken = default) =>
        WriteAsync(() => inner.PopulateStoreAsync(indexTriggers, cancellationToken));

    public Task<global::Elsa.Common.Models.Result<WorkflowDefinition>> AddAsync(MaterializedWorkflow materializedWorkflow,
        CancellationToken cancellationToken = default) =>
        WriteAsync(() => inner.AddAsync(materializedWorkflow, cancellationToken));

    public Task<global::Elsa.Common.Models.Result<WorkflowDefinition>> AddAsync(MaterializedWorkflow materializedWorkflow,
        bool indexTriggers, CancellationToken cancellationToken = default) =>
        WriteAsync(() => inner.AddAsync(materializedWorkflow, indexTriggers, cancellationToken));

    private async Task<T> WriteAsync<T>(Func<Task<T>> work)
    {
        var before = write.Active;
        write.Active = true;
        try { return await work(); }
        finally { write.Active = before; }
    }
}

internal sealed class GuardedDefinitionStore(IWorkflowDefinitionStore inner, RegistryWrite registry, ITenantAccessor tenant)
    : IWorkflowDefinitionStore
{
    public async Task SaveAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
    {
        await RefuseSaveAsync([definition], cancellationToken);
        await inner.SaveAsync(definition, cancellationToken);
    }

    public async Task SaveManyAsync(IEnumerable<WorkflowDefinition> definitions, CancellationToken cancellationToken = default)
    {
        var all = definitions.ToList();
        await RefuseSaveAsync(all, cancellationToken);
        await inner.SaveManyAsync(all, cancellationToken);
    }

    public async Task<WorkflowDefinitionUpdateResult> TryUpdateLatestAsync(WorkflowDefinitionFilter filter,
        Func<WorkflowDefinition, bool> matchesExpected, Func<WorkflowDefinition, WorkflowDefinition> update,
        CancellationToken cancellationToken = default)
    {
        if (!registry.Active)
            RefuseForeign(await inner.FindManyAsync(filter, cancellationToken));
        return await inner.TryUpdateLatestAsync(filter, matchesExpected, current =>
        {
            var next = update(current);
            if (!registry.Active) RefuseForeign([next]);
            return next;
        }, cancellationToken);
    }

    public async Task<long> DeleteAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default)
    {
        if (!registry.Active)
            RefuseForeign(await inner.FindManyAsync(filter, cancellationToken));
        return await inner.DeleteAsync(filter, cancellationToken);
    }

    private async Task RefuseSaveAsync(IReadOnlyCollection<WorkflowDefinition> definitions, CancellationToken ct)
    {
        if (registry.Active || definitions.Count == 0) return;
        RefuseForeign(definitions);

        // Not only what is written: where it is written. A version of the tenant's own under a shared definition id
        // would unpublish the shared ones, and Elsa saves one row by its id alone, whoever's it is.
        var ids = definitions.Select(d => d.Id).Where(id => id is not null).ToList();
        var definitionIds = definitions.Select(d => d.DefinitionId).Where(id => id is not null).Distinct().ToList();
        foreach (var filter in new[]
        {
            new WorkflowDefinitionFilter { Ids = ids }, new WorkflowDefinitionFilter { DefinitionIds = definitionIds }
        })
            RefuseForeign(await inner.FindManyAsync(filter, ct));
    }

    // A row without a tenant yet gets the current one when it is saved.
    private void RefuseForeign(IEnumerable<WorkflowDefinition> definitions)
    {
        foreach (var definition in definitions)
        {
            if (SharedWorkflowGuard.IsShared(definition)) throw SharedWorkflowGuard.Shared(definition.DefinitionId);
            if (!string.IsNullOrEmpty(definition.TenantId) && definition.TenantId != tenant.TenantId)
                throw new SharedWorkflowException($"'{definition.DefinitionId}' is not this tenant's workflow.");
        }
    }

    public Task<WorkflowDefinition?> FindAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default) =>
        inner.FindAsync(filter, cancellationToken);

    public Task<WorkflowDefinition?> FindAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindAsync(filter, order, cancellationToken);

    public Task<Page<WorkflowDefinition>> FindManyAsync(WorkflowDefinitionFilter filter, PageArgs pageArgs,
        CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, pageArgs, cancellationToken);

    public Task<Page<WorkflowDefinition>> FindManyAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, PageArgs pageArgs, CancellationToken cancellationToken = default) =>
        inner.FindManyAsync(filter, order, pageArgs, cancellationToken);

    public Task<IEnumerable<WorkflowDefinition>> FindManyAsync(WorkflowDefinitionFilter filter,
        CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, cancellationToken);

    public Task<IEnumerable<WorkflowDefinition>> FindManyAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindManyAsync(filter, order, cancellationToken);

    public Task<Page<WorkflowDefinitionSummary>> FindSummariesAsync(WorkflowDefinitionFilter filter, PageArgs pageArgs,
        CancellationToken cancellationToken = default) => inner.FindSummariesAsync(filter, pageArgs, cancellationToken);

    public Task<Page<WorkflowDefinitionSummary>> FindSummariesAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, PageArgs pageArgs, CancellationToken cancellationToken = default) =>
        inner.FindSummariesAsync(filter, order, pageArgs, cancellationToken);

    public Task<IEnumerable<WorkflowDefinitionSummary>> FindSummariesAsync(WorkflowDefinitionFilter filter,
        CancellationToken cancellationToken = default) => inner.FindSummariesAsync(filter, cancellationToken);

    public Task<IEnumerable<WorkflowDefinitionSummary>> FindSummariesAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindSummariesAsync(filter, order, cancellationToken);

    public Task<WorkflowDefinition?> FindLastVersionAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken) =>
        inner.FindLastVersionAsync(filter, cancellationToken);

    public Task<bool> AnyAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default) =>
        inner.AnyAsync(filter, cancellationToken);

    public Task<long> CountDistinctAsync(CancellationToken cancellationToken = default) =>
        inner.CountDistinctAsync(cancellationToken);

    public Task<bool> GetIsNameUnique(string name, string? definitionId = null, CancellationToken cancellationToken = default) =>
        inner.GetIsNameUnique(name, definitionId, cancellationToken);
}

/// <summary>Refuses before the manager's notifications delete anything that belongs to the definition.</summary>
internal sealed class GuardedDefinitionManager(IWorkflowDefinitionManager inner, IWorkflowDefinitionStore store)
    : IWorkflowDefinitionManager
{
    public async Task<long> DeleteByDefinitionIdAsync(string definitionId, CancellationToken cancellationToken = default)
    {
        await RefuseSharedAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId }, cancellationToken);
        return await inner.DeleteByDefinitionIdAsync(definitionId, cancellationToken);
    }

    public async Task<bool> DeleteByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await RefuseSharedAsync(new WorkflowDefinitionFilter { Id = id }, cancellationToken);
        return await inner.DeleteByIdAsync(id, cancellationToken);
    }

    public async Task<bool> DeleteVersionAsync(string definitionId, int version, CancellationToken cancellationToken = default)
    {
        await RefuseSharedAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = definitionId, VersionOptions = VersionOptions.SpecificVersion(version)
        }, cancellationToken);
        return await inner.DeleteVersionAsync(definitionId, version, cancellationToken);
    }

    public async Task<bool> DeleteVersionAsync(WorkflowDefinition definitionToDelete, CancellationToken cancellationToken)
    {
        if (SharedWorkflowGuard.IsShared(definitionToDelete))
            throw SharedWorkflowGuard.Shared(definitionToDelete.DefinitionId);
        await RefuseSharedAsync(new WorkflowDefinitionFilter { Id = definitionToDelete.Id }, cancellationToken);
        return await inner.DeleteVersionAsync(definitionToDelete, cancellationToken);
    }

    public async Task<long> BulkDeleteByDefinitionIdsAsync(IEnumerable<string> definitionIds,
        CancellationToken cancellationToken = default)
    {
        var all = definitionIds.ToList();
        await RefuseSharedAsync(new WorkflowDefinitionFilter { DefinitionIds = all }, cancellationToken);
        return await inner.BulkDeleteByDefinitionIdsAsync(all, cancellationToken);
    }

    public async Task<long> BulkDeleteByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var all = ids.ToList();
        await RefuseSharedAsync(new WorkflowDefinitionFilter { Ids = all }, cancellationToken);
        return await inner.BulkDeleteByIdsAsync(all, cancellationToken);
    }

    public Task<WorkflowDefinition> RevertVersionAsync(string definitionId, int version,
        CancellationToken cancellationToken = default) =>
        inner.RevertVersionAsync(definitionId, version, cancellationToken); // writes through the store only

    private async Task RefuseSharedAsync(WorkflowDefinitionFilter filter, CancellationToken ct)
    {
        if ((await store.FindManyAsync(filter, ct)).FirstOrDefault(SharedWorkflowGuard.IsShared) is { } shared)
            throw SharedWorkflowGuard.Shared(shared.DefinitionId);
    }
}
