using Carter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <summary>
/// <c>/api/elsa/problems</c> and <c>/api/elsa/problem-contacts</c>: the module's own routes, beside Elsa's pipeline.
/// <see cref="ProblemService"/> decides who is let in, and answers 404 to everyone else.
/// </summary>
public sealed class ProblemEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet("problems", async (ITenantContext tenant, IAccessScopes access, HttpContext http, CancellationToken ct) =>
                tenant.TenantId is null ? Results.NotFound() : Result(await Service(http, access).ListAsync(ct), http))
            .RequireAuthorization()
            .WithName("Elsa_WorkflowProblems")
            .WithSummary("The open workflow problems, for a named contact or whoever manages the tenant's workflows.");

        app.MapGet("problems/{id}", async (string id, ITenantContext tenant, IAccessScopes access, HttpContext http,
                    CancellationToken ct) =>
                tenant.TenantId is null ? Results.NotFound() : Result(await Service(http, access).GetAsync(id, ct), http))
            .RequireAuthorization()
            .WithName("Elsa_WorkflowProblem")
            .WithSummary("One workflow problem, open or closed.");

        app.MapPost("problems/{id}/handled", async (string id, ITenantContext tenant, IAccessScopes access,
                    HttpContext http, CancellationToken ct) =>
                tenant.TenantId is null
                    ? Results.NotFound()
                    : Result(await Service(http, access).MarkHandledAsync(id, ct), http))
            .RequireAuthorization()
            .WithName("Elsa_HandleWorkflowProblem")
            .WithSummary("Marks a failure or a start problem as handled. It does not restart or cancel any run.");

        app.MapGet("problem-contacts", async (ITenantContext tenant, IAccessScopes access, HttpContext http,
                    CancellationToken ct) =>
                tenant.TenantId is null ? Results.NotFound() : Result(await Service(http, access).ContactsAsync(ct), http))
            .RequireAuthorization()
            .WithName("Elsa_WorkflowProblemContacts")
            .WithSummary("The people alerted of workflow problems.");

        app.MapPut("problem-contacts", async (ProblemContacts contacts, ITenantContext tenant, IAccessScopes access,
                HttpContext http, CancellationToken ct) =>
            {
                if (tenant.TenantId is null) return Results.NotFound();
                if (!MemberCheck.Available) return Results.Problem(MemberCheck.OldPlatform,
                    statusCode: StatusCodes.Status501NotImplemented);
                return await MemberCheck.SetAsync(Service(http, access), contacts, http, result => Result(result, http), ct);
            })
            .RequireAuthorization()
            .WithName("Elsa_SetWorkflowProblemContacts")
            .WithSummary("Names who is alerted of workflow problems, replacing the list.");
    }

    private static ProblemService Service(HttpContext http, IAccessScopes access) =>
        new((ProblemStore)http.RequestServices.GetService(typeof(ProblemStore))!, access);

    private static IResult Result<T>(ProblemResult<T> result, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return result.Status switch
        {
            StatusCodes.Status200OK => Results.Json(result.Value),
            StatusCodes.Status404NotFound => Results.NotFound(),
            var status => Results.Problem(result.Error, statusCode: status)
        };
    }
}
