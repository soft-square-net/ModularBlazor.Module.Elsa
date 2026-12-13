using Carter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>A listed workflow provider: a module that offers its records to a business domain's workflows.</summary>
public sealed record ProviderItem(string Domain, string Module, string Version);

/// <param name="Problems">What is wrong with the setup, as the module logs it. Only tenant-wide managers see these.</param>
public sealed record ProviderPage(IReadOnlyList<ProviderItem> Items, IReadOnlyList<string> Problems);

/// <summary>
/// <c>GET /api/elsa/providers</c>: the listed, active workflow providers, and what is wrong with the listing. For
/// holders of <c>workflow.run</c> on the whole tenant; everyone else gets 404.
/// </summary>
public sealed class ProviderListEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet("providers", async (ITenantContext tenant, IAccessScopes access, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (tenant.TenantId is not { } tenantId) return Results.NotFound();
                if (!(await PressAccess.OfAsync(access, ct)).Run.Tenant) return Results.NotFound();

                // The directory is in the engine's container, not the module's: with per-tenant engines, the caller's.
                var engine = (IElsaRunner)http.RequestServices.GetService(typeof(IElsaRunner))!;
                try
                {
                    return Results.Json(await engine.RunInTenantAsync(tenantId, (services, _) =>
                    {
                        var directory = (ProviderDirectory)services.GetService(typeof(ProviderDirectory))!;
                        return Task.FromResult(new ProviderPage(
                            [.. directory.Listed().Select(p => new ProviderItem(p.Domain, p.Provider.Module, p.Provider.Version))
                                .OrderBy(p => p.Domain, StringComparer.Ordinal).ThenBy(p => p.Module, StringComparer.Ordinal)],
                            directory.Problems()));
                    }, ct));
                }
                catch (ElsaTenantUnavailableException exception)
                {
                    // A tenant with no engine lists nothing, and that is the problem with its setup.
                    return Results.Json(new ProviderPage([], [exception.Message]));
                }
            })
            .RequireAuthorization()
            .WithName("Elsa_Providers")
            .WithSummary("The workflow providers this deployment lists, and the problems with them.");
}
