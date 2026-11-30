using System.Text.Json;
using Elsa.Common.Entities;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>Set, in a scope, while the engine imports a provider's default workflows.</summary>
internal sealed class ProviderImport
{
    public string? Provider { get; set; }
}

/// <summary>
/// The rules of business domains, on every write of a definition, whoever writes: also an author with rights for the
/// whole tenant, and whether or not the press filter is on.
/// <list type="bullet">
/// <item>One definition, one domain, in every version. A definition that says none and uses no provider's step is the
/// newsroom's, and nothing changes for it.</item>
/// <item>Outside the newsroom a definition holds only neutral steps and its own domain's provider steps, has no press
/// label, and cannot be used as a step of another.</item>
/// <item>A provider's default workflow is read-only: only the engine's import writes it.</item>
/// </list>
/// Like <see cref="SharedWorkflowGuard"/> it sits on Elsa's definition store, which everything that writes goes through.
/// </summary>
internal static class DomainGuard
{
    public static void Protect(IServiceCollection services)
    {
        services.AddScoped<ProviderImport>();
        SharedWorkflowGuard.Decorate<IWorkflowDefinitionStore>(services, (provider, inner) =>
            new DomainDefinitionStore(inner, provider, provider.GetRequiredService<ProviderImport>()));
        SharedWorkflowGuard.Decorate<IWorkflowDefinitionManager>(services, (provider, inner) =>
            new DomainDefinitionManager(inner, provider.GetRequiredService<IWorkflowDefinitionStore>()));
    }

    /// <summary>In front of Elsa's endpoints: a refused write answers 400.</summary>
    public static async Task AnswerRefusalsAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context); }
        catch (WorkflowDomainException refused) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(
                new { status = 400, title = "The workflow breaks a rule of business domains.", detail = refused.Message },
                (JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
        }
    }

    internal static WorkflowDomainException ReadOnly(string definitionId, string provider) => new(
        $"'{definitionId}' is a default workflow of module '{provider}': it is read-only. To change it, copy it under " +
        "a new definition id.");
}

internal sealed class DomainDefinitionStore(IWorkflowDefinitionStore inner, IServiceProvider services, ProviderImport import)
    : IWorkflowDefinitionStore
{
    public async Task SaveAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
    {
        await CheckAsync([definition], cancellationToken);
        await inner.SaveAsync(definition, cancellationToken);
    }

    public async Task SaveManyAsync(IEnumerable<WorkflowDefinition> definitions, CancellationToken cancellationToken = default)
    {
        var all = definitions.ToList();
        await CheckAsync(all, cancellationToken);
        await inner.SaveManyAsync(all, cancellationToken);
    }

    public async Task<WorkflowDefinitionUpdateResult> TryUpdateLatestAsync(WorkflowDefinitionFilter filter,
        Func<WorkflowDefinition, bool> matchesExpected, Func<WorkflowDefinition, WorkflowDefinition> update,
        CancellationToken cancellationToken = default)
    {
        // What the update makes can only be seen inside it, where nothing can be looked up: look first.
        var versions = (await inner.FindManyAsync(filter, cancellationToken)).ToList();
        if (versions.Select(WorkflowDomains.ProviderOf).FirstOrDefault(p => p is not null) is { } provider &&
            import.Provider != provider)
            throw DomainGuard.ReadOnly(versions[0].DefinitionId, provider);
        var changed = versions.Select(Copy).Select(update).ToList();
        await CheckAsync(changed, cancellationToken);
        return await inner.TryUpdateLatestAsync(filter, matchesExpected, current =>
        {
            var domain = WorkflowDomains.LabelOf(current);
            var next = update(current);
            if (domain is not null) next.CustomProperties[WorkflowDomains.Property] = domain;
            return next;
        }, cancellationToken);
    }

    private static WorkflowDefinition Copy(WorkflowDefinition d)
    {
        var copy = d.ShallowClone();
        copy.CustomProperties = new Dictionary<string, object>(d.CustomProperties);
        return copy;
    }

    public async Task<long> DeleteAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default)
    {
        await RefuseProviderAsync(inner, filter, import.Provider, cancellationToken);
        return await inner.DeleteAsync(filter, cancellationToken);
    }

    internal static async Task RefuseProviderAsync(IWorkflowDefinitionStore store, WorkflowDefinitionFilter filter,
        string? importing, CancellationToken ct)
    {
        foreach (var definition in await store.FindManyAsync(filter, ct))
            if (WorkflowDomains.ProviderOf(definition) is { } provider && provider != importing)
                throw DomainGuard.ReadOnly(definition.DefinitionId, provider);
    }

    private async Task CheckAsync(IReadOnlyCollection<WorkflowDefinition> definitions, CancellationToken ct)
    {
        foreach (var group in definitions.GroupBy(d => d.DefinitionId, StringComparer.Ordinal))
        {
            var existing = string.IsNullOrEmpty(group.Key)
                ? []
                : (await inner.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = group.Key }, ct)).ToList();

            var owner = existing.Select(WorkflowDomains.ProviderOf).FirstOrDefault(p => p is not null);
            if (owner is not null && import.Provider != owner) throw DomainGuard.ReadOnly(group.Key, owner);
            foreach (var definition in group)
                if (WorkflowDomains.ProviderOf(definition) is { } claimed && import.Provider != claimed)
                    throw DomainGuard.ReadOnly(group.Key, claimed);

            var labels = existing.Select(WorkflowDomains.LabelOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            if (labels.Count > 1)
                throw new WorkflowDomainException($"The versions of '{group.Key}' name different domains.");
            var domain = labels.SingleOrDefault();
            foreach (var definition in group) domain = await CheckAsync(definition, domain, existing, ct);
        }
    }

    /// <returns>The domain label the definition now has to keep; null for the newsroom.</returns>
    private async Task<string?> CheckAsync(WorkflowDefinition definition, string? kept,
        IReadOnlyList<WorkflowDefinition> existing, CancellationToken ct)
    {
        var types = WorkflowDomains.TypesIn(definition.StringData)
            ?? throw new WorkflowDomainException("The workflow's activities are not valid JSON.");
        var stated = WorkflowDomains.LabelOf(definition);
        var hasProviderSteps = types.Any(t => t.StartsWith(ProviderTypes.Prefix, StringComparison.Ordinal));
        if (kept is null && stated is null && !hasProviderSteps) return null;

        var used = hasProviderSteps
            ? WorkflowDomains.DomainsUsed(types, services.GetRequiredService<IActivityRegistry>())
            : [];
        if (used.Count > 1)
            throw new WorkflowDomainException(
                $"A workflow belongs to one domain; it has steps of {string.Join(" and ", used)}.");
        var domain = kept ?? stated ?? used.SingleOrDefault() ?? WorkflowDomain.Newsroom;
        if (stated is not null && stated != domain)
            throw new WorkflowDomainException($"'{definition.DefinitionId}' belongs to domain '{domain}', not '{stated}'.");
        if (used.Count == 1 && used[0] != domain)
            throw new WorkflowDomainException(
                $"'{definition.DefinitionId}' belongs to domain '{domain}'; it may not use steps of '{used[0]}'.");
        if (domain == WorkflowDomain.Newsroom) return stated;

        if (types.FirstOrDefault(t => !t.StartsWith(ProviderTypes.Prefix, StringComparison.Ordinal) &&
                                      !WorkflowDomains.IsNeutral(t)) is { } other)
            throw new WorkflowDomainException($"A workflow of domain '{domain}' may not use '{other}'.");
        if (ElsaPressDefinitions.LabelOf(definition) != PressLabel.System)
            throw new WorkflowDomainException($"A workflow of domain '{domain}' has no press.");
        if (definition.Options?.UsableAsActivity == true)
            throw new WorkflowDomainException($"A workflow of domain '{domain}' cannot be a step of another workflow.");

        // A definition takes a domain once, and not over versions that did something else.
        if (kept is null)
        {
            foreach (var earlier in existing)
                if (ElsaPressDefinitions.LabelOf(earlier) != PressLabel.System ||
                    WorkflowDomains.TypesIn(earlier.StringData) is not { } before ||
                    before.Any(t => !t.StartsWith(ProviderTypes.Prefix, StringComparison.Ordinal) &&
                                    !WorkflowDomains.IsNeutral(t)))
                    throw new WorkflowDomainException(
                        $"'{definition.DefinitionId}' was another domain's workflow: use a new definition.");
            if (existing.Count > 0 && await services.GetRequiredService<IWorkflowInstanceStore>().CountAsync(
                    new global::Elsa.Workflows.Management.Filters.WorkflowInstanceFilter
                    {
                        DefinitionId = definition.DefinitionId
                    }, ct) > 0)
                throw new WorkflowDomainException(
                    $"'{definition.DefinitionId}' has runs already: use a new definition for domain '{domain}'.");
        }

        definition.CustomProperties[WorkflowDomains.Property] = domain;
        return domain;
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

/// <summary>Refuses before the manager's notifications delete a provider workflow's runs.</summary>
internal sealed class DomainDefinitionManager(IWorkflowDefinitionManager inner, IWorkflowDefinitionStore store)
    : IWorkflowDefinitionManager
{
    private Task RefuseAsync(WorkflowDefinitionFilter filter, CancellationToken ct) =>
        DomainDefinitionStore.RefuseProviderAsync(store, filter, null, ct);

    public async Task<long> DeleteByDefinitionIdAsync(string definitionId, CancellationToken cancellationToken = default)
    {
        await RefuseAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId }, cancellationToken);
        return await inner.DeleteByDefinitionIdAsync(definitionId, cancellationToken);
    }

    public async Task<bool> DeleteByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        await RefuseAsync(new WorkflowDefinitionFilter { Id = id }, cancellationToken);
        return await inner.DeleteByIdAsync(id, cancellationToken);
    }

    public async Task<bool> DeleteVersionAsync(string definitionId, int version, CancellationToken cancellationToken = default)
    {
        await RefuseAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = definitionId, VersionOptions = VersionOptions.SpecificVersion(version)
        }, cancellationToken);
        return await inner.DeleteVersionAsync(definitionId, version, cancellationToken);
    }

    public async Task<bool> DeleteVersionAsync(WorkflowDefinition definitionToDelete, CancellationToken cancellationToken)
    {
        await RefuseAsync(new WorkflowDefinitionFilter { Id = definitionToDelete.Id }, cancellationToken);
        return await inner.DeleteVersionAsync(definitionToDelete, cancellationToken);
    }

    public async Task<long> BulkDeleteByDefinitionIdsAsync(IEnumerable<string> definitionIds,
        CancellationToken cancellationToken = default)
    {
        var all = definitionIds.ToList();
        await RefuseAsync(new WorkflowDefinitionFilter { DefinitionIds = all }, cancellationToken);
        return await inner.BulkDeleteByDefinitionIdsAsync(all, cancellationToken);
    }

    public async Task<long> BulkDeleteByIdsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var all = ids.ToList();
        await RefuseAsync(new WorkflowDefinitionFilter { Ids = all }, cancellationToken);
        return await inner.BulkDeleteByIdsAsync(all, cancellationToken);
    }

    public Task<WorkflowDefinition> RevertVersionAsync(string definitionId, int version,
        CancellationToken cancellationToken = default) =>
        inner.RevertVersionAsync(definitionId, version, cancellationToken); // writes through the store only
}
