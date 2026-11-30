using Carter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// <c>/api/elsa/decisions/{id}</c>: the platform's decision-task routes. They are the module's own routes, beside Elsa's
/// pipeline, so no workflow permission is asked, and none helps: <see cref="DecisionService"/> lets only the task's
/// assignee in, and answers 404 to everyone else.
/// </summary>
public sealed class DecisionEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("decisions/{id}", async (string id, IAccessScopes access, ITenantContext tenant,
                HttpContext http, CancellationToken ct) =>
            {
                if (tenant.TenantId is null) return Results.NotFound();
                return Result(await Service(http).GetAsync(tenant.TenantId, access.UserId, id, ct,
                    access.IsActing ? access.ActorId : null), http);
            })
            .RequireAuthorization()
            .WithName("Elsa_DecisionTask")
            .WithSummary("A decision task, for a caller who may answer it now or who answered it. 404 for everyone else.");

        app.MapPost("decisions/{id}/answer", async (string id, DecisionAnswerRequest answer, IAccessScopes access,
                ITenantContext tenant, HttpContext http, CancellationToken ct) =>
            {
                if (tenant.TenantId is not { } tenantId) return Results.NotFound();
                return Result(await Service(http).AnswerAsync(tenantId, access.UserId, id, answer, ct,
                    access.IsActing ? access.ActorId : null), http);
            })
            .RequireAuthorization()
            .WithName("Elsa_AnswerDecisionTask")
            .WithSummary("Answers a decision task. The first answer wins (409 after it); 400 when the answer does not fit the task.");
    }

    private static DecisionService Service(HttpContext http) =>
        (DecisionService)http.RequestServices.GetService(typeof(DecisionService))!;

    private static IResult Result(DecisionResult result, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return result.Status switch
        {
            StatusCodes.Status200OK => Results.Json(result.Task),
            StatusCodes.Status404NotFound => Results.NotFound(),
            var status => Results.Json(result.Problem, statusCode: status)
        };
    }
}
