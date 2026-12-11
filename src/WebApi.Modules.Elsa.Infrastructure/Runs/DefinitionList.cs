using Carter;
using Elsa.Common.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>One workflow of the tenant, as its latest version says. No activities, variables or inputs.</summary>
/// <param name="Press">The press label the workflow belongs to, or <c>system</c>.</param>
/// <param name="CanDesign">The caller may change it (holds workflow.design for its press, or tenant-wide).</param>
public sealed record DefinitionItem(
    string DefinitionId, string Name, string Press, int Version, bool Published, bool Shipped, DateTimeOffset CreatedAt,
    bool CanDesign);

/// <param name="StudioServed">This deployment serves Elsa Studio, so the page may offer to open it.</param>
public sealed record DefinitionPage(IReadOnlyList<DefinitionItem> Items, bool StudioServed);

internal static class DefinitionListRules
{
    public static DefinitionItem Of(WorkflowDefinition latest, PressAccess access, bool shipped) => new(
        latest.DefinitionId, latest.Name ?? latest.DefinitionId, ElsaPressDefinitions.LabelOf(latest), latest.Version,
        latest.IsPublished, shipped, latest.CreatedAt, access.Design.CanChange(ElsaPressDefinitions.LabelOf(latest)));

    public static bool MaySee(PressAccess access, WorkflowDefinition latest, bool shipped) =>
        access.View.CanRead(ElsaPressDefinitions.LabelOf(latest), shipped);
}

/// <summary>
/// <c>GET /api/elsa/definitions</c>: the workflows the caller may see (<c>workflow.view</c>, by press), newest version
/// of each. Everyone else gets 404.
/// </summary>
public sealed class DefinitionListEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet("definitions", async (ITenantContext tenant, IAccessScopes access, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (tenant.TenantId is not { } tenantId) return Results.NotFound();
                var press = await PressAccess.OfAsync(access, ct);
                if (!RunListRules.HasAnyRight(press.View)) return Results.NotFound();

                var engine = (IElsaRunner)http.RequestServices.GetService(typeof(IElsaRunner))!;
                var items = await engine.RunInTenantAsync(tenantId, async (services, token) =>
                {
                    var store = services.GetRequiredService<IWorkflowDefinitionStore>();
                    var shipped = services.GetRequiredService<ShippedWorkflowCatalog>();
                    var latest = await store.FindManyAsync(
                        new WorkflowDefinitionFilter { VersionOptions = VersionOptions.Latest }, token);
                    return latest.Where(d => DefinitionListRules.MaySee(press, d, shipped.AreShipped([d])))
                        .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                        .Select(d => DefinitionListRules.Of(d, press, shipped.AreShipped([d]))).ToList();
                }, ct);

                var studio = http.RequestServices.GetService(typeof(IElsaStudio)) is IElsaStudio s && await s.IsServedAsync(ct);
                return Results.Json(new DefinitionPage(items, studio));
            })
            .RequireAuthorization()
            .WithName("Elsa_Definitions")
            .WithSummary("The tenant's workflows the caller may see, with whether they may change each.");
}
