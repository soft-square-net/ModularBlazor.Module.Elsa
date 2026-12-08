using Elsa.Common.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Lookups;

/// <summary>One workflow definition as <c>elsa.workflows</c> lists it.</summary>
public sealed class WorkflowLookupRow
{
    /// <summary>The definition id, the lookup's key (what a binding stores).</summary>
    public string DefinitionId { get; init; } = "";

    /// <summary>The definition's name, or its id when it has none.</summary>
    public string Name { get; init; } = "";

    /// <summary>The version the row shows: the published one, or the latest one of a definition with none published.</summary>
    public int Version { get; init; }

    /// <summary>Written in code and shared by every tenant (<c>TenantId = '*'</c>), read-only for a tenant.</summary>
    public bool System { get; init; }

    /// <summary>The press the definition belongs to, or <c>system</c> (the tenant's, no press).</summary>
    public string Press { get; init; } = PressLabel.System;

    /// <summary>The definition has a published version. False only when resolving keys.</summary>
    public bool Live { get; init; } = true;
}

/// <summary>Reads <c>elsa.workflows</c>' rows from Elsa's store, as the request's tenant and caller.</summary>
internal static class WorkflowLookupRows
{
    public static async Task<IReadOnlyList<WorkflowLookupRow>> LoadAsync(IServiceProvider services, bool listing,
        CancellationToken ct)
    {
        // Elsa refuses to run without a tenant; a request without one lists nothing.
        if (services.GetService<ITenantContext>()?.Tenant?.Id is not { Length: > 0 } tenantId) return [];

        var view = PressScope.From(await services.GetRequiredService<IAccessScopes>()
            .ScopesAsync(ElsaLookups.ViewPermission, ct));
        var pressFilter = services.GetRequiredService<IConfiguration>().GetValue(ElsaPressFilter.Setting, false);
        if (Restriction(view, pressFilter) is not { } scope) return [];

        return await services.GetRequiredService<IElsaRunner>().RunInTenantAsync(tenantId, async (engine, token) =>
        {
            var store = engine.GetRequiredService<IWorkflowDefinitionStore>();
            var published = await store.FindManyAsync(
                new WorkflowDefinitionFilter { VersionOptions = VersionOptions.Published }, token);
            IEnumerable<WorkflowDefinition> latest = [];
            if (!listing)
                latest = await store.FindManyAsync(
                    new WorkflowDefinitionFilter { VersionOptions = VersionOptions.Latest }, token);

            // A press's right reaches a system-labelled definition only when every version is a shipped file.
            Func<string, bool> shipped = _ => false;
            if (scope is { Tenant: false })
            {
                var catalog = engine.GetRequiredService<ShippedWorkflowCatalog>();
                var candidates = published.Concat(latest)
                    .Where(d => ElsaPressDefinitions.LabelOf(d) == PressLabel.System && catalog.Ships(d.DefinitionId))
                    .Select(d => d.DefinitionId).Distinct().ToList();
                var shippedIds = new HashSet<string>(StringComparer.Ordinal);
                if (candidates.Count > 0)
                    shippedIds.UnionWith((await store.FindManyAsync(
                            new WorkflowDefinitionFilter { DefinitionIds = candidates }, token))
                        .GroupBy(d => d.DefinitionId)
                        .Where(g => catalog.AreShipped(g.ToList()))
                        .Select(g => g.Key));
                shipped = shippedIds.Contains;
            }

            return Rows(published, latest, scope, shipped);
        }, ct);
    }

    /// <summary>
    /// What the caller's <c>workflow.view</c> lets the lookup list, as on Elsa's API: tenant-wide (the scope with
    /// <c>Tenant</c>), some presses (only when the press filter is on), or nothing (null).
    /// </summary>
    public static PressScope? Restriction(PressScope view, bool pressFilter) =>
        view.Tenant ? view : pressFilter && view.Presses.Count > 0 ? view : null;

    /// <summary>
    /// The rows: each published definition, then (when resolving keys) each definition whose latest version is the only
    /// one left and is not published, marked not live. Elsa's own internal definitions (<c>IsSystem</c>) are never listed.
    /// </summary>
    public static IReadOnlyList<WorkflowLookupRow> Rows(IEnumerable<WorkflowDefinition> published,
        IEnumerable<WorkflowDefinition> latest, PressScope scope, Func<string, bool> shipped)
    {
        var rows = new Dictionary<string, WorkflowLookupRow>(StringComparer.Ordinal);
        foreach (var definition in published.Where(d => !d.IsSystem))
            rows.TryAdd(definition.DefinitionId, Row(definition, live: true));
        foreach (var definition in latest.Where(d => !d.IsSystem))
            rows.TryAdd(definition.DefinitionId, Row(definition, live: false));

        return rows.Values
            .Where(r => scope.CanRead(r.Press, shipped(r.DefinitionId)))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static WorkflowLookupRow Row(WorkflowDefinition definition, bool live) => new()
    {
        DefinitionId = definition.DefinitionId,
        Name = string.IsNullOrWhiteSpace(definition.Name) ? definition.DefinitionId : definition.Name,
        Version = definition.Version,
        System = SharedWorkflowGuard.IsShared(definition),
        Press = ElsaPressDefinitions.LabelOf(definition),
        Live = live
    };
}
