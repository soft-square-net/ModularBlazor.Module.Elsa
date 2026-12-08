using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Lookups;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Lookups;

/// <summary>
/// The module's lookups, served by the host under <c>/api/elsa/lookups/{name}</c>.
/// <list type="bullet">
/// <item><c>elsa.workflows</c>: the tenant's published workflow definitions, one item per definition (its published
/// version): key = the definition id, text = its name, searched on the name and the id, ordered by the name. Filters: a
/// system workflow (one written in code and shared by every tenant, <c>TenantId = '*'</c>) or the tenant's own, and the
/// press (picked from <c>content.presses</c>). Columns: the published version, system, press and whether it is live.
/// Needs <c>workflow.view</c>, the permission that reads definitions through Elsa's API.</item>
/// </list>
/// <para>
/// Elsa's definitions live in Elsa's own store, in its own container (shared database or the tenant's own), not in a
/// DbSet of the module, so the source reads them through the engine as the request's tenant, the same way the module's
/// other work outside Elsa's API does. The caller's press scopes then apply as they do on Elsa's API: with the press
/// filter off only a tenant-wide <c>workflow.view</c> lists anything, with it on a press's right lists that press's
/// workflows and the shipped defaults.
/// </para>
/// <para>
/// Search and queries list published workflows only. Resolving keys also answers a definition whose latest version is
/// not published any more (retracted or only a draft), with its name marked and <c>Live</c> false, so a stored binding
/// keeps its text. A deleted definition is gone from Elsa's store and no longer resolves.
/// </para>
/// </summary>
public sealed class ElsaLookups : ILookupModule
{
    public const string Workflows = "workflows";

    /// <summary>The permission the lookup needs, the module's read permission.</summary>
    public const string ViewPermission = "workflow.view";

    /// <summary>The mark added to a workflow that has no published version, per culture.</summary>
    public const string GoneEn = " (unpublished)", GoneAr = " (غير منشور)";

    public void Register(ILookupBuilder lookups) =>
        lookups.For<WorkflowLookupRow>(Workflows)
            .Label("Workflows", "The tenant's published workflow definitions, latest published version.")
            .Key(w => w.DefinitionId)
            .Text(w => w.Live ? w.Name : w.Name + GoneEn)
            .Text("ar", w => w.Live ? w.Name : w.Name + GoneAr)
            .SearchOn(nameof(WorkflowLookupRow.Name), nameof(WorkflowLookupRow.DefinitionId))
            .OrderBy(w => w.Name)
            .FilterOn(nameof(WorkflowLookupRow.System), "System workflow (shared by every tenant)")
            .FilterOn(nameof(WorkflowLookupRow.Press), "Press", "content.presses")
            .Columns(nameof(WorkflowLookupRow.Version), nameof(WorkflowLookupRow.System),
                nameof(WorkflowLookupRow.Press), nameof(WorkflowLookupRow.Live))
            .Permission(ViewPermission)
            .Source(services =>
            {
                var http = services.GetService<IHttpContextAccessor>()?.HttpContext;
                var listing = ListsOnlyPublished(http?.Request.Path.Value);
                // The builder's source is synchronous; Elsa's store is not. The list is small (one row per definition)
                // and ASP.NET Core has no synchronization context to deadlock on.
                return WorkflowLookupRows.LoadAsync(services, listing, http?.RequestAborted ?? CancellationToken.None)
                    .GetAwaiter().GetResult().AsQueryable();
            });

    /// <summary>
    /// Whether the request searches or queries <c>elsa.workflows</c> (<c>GET .../lookups/workflows</c>,
    /// <c>POST .../workflows/query</c>): those list published workflows only. Anything else, <c>.../workflows/keys</c> and
    /// another module's in-process resolve, also reads definitions with no published version, so a stored binding still
    /// resolves. The platform applies a lookup's fixed filter to resolving keys too, so the difference is made in the source.
    /// </summary>
    public static bool ListsOnlyPublished(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var trimmed = path.TrimEnd('/');
        return trimmed.EndsWith("/lookups/" + Workflows, StringComparison.OrdinalIgnoreCase)
               || trimmed.EndsWith("/lookups/" + Workflows + "/query", StringComparison.OrdinalIgnoreCase);
    }
}
