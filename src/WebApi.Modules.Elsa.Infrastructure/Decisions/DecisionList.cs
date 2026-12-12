using Carter;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// One open question, as a workflow manager sees it: what is asked, of which run, whom it waits for by kind, and when it
/// is due. <b>Not</b> who: no user, unit or approver is named, and no answer, choice or field is shown.
/// </summary>
/// <param name="WaitsFor"><c>user</c>, <c>unit</c>, <c>permission</c>, <c>approvers</c> (a record's approvers) or
/// <c>nobody</c> (no one can answer it now).</param>
public sealed record DecisionItem(
    string Id, string RunId, string DefinitionId, IReadOnlyDictionary<string, string> Titles, string WaitsFor,
    DateTimeOffset CreatedAt, DateTimeOffset? DueAt, bool Overdue);

public sealed record DecisionListPage(IReadOnlyList<DecisionItem> Items, int Total);

internal static class DecisionListRules
{
    public const int MaxTake = 100;

    public static (int Skip, int Take) Paging(int? skip, int? take) =>
        (Math.Max(skip ?? 0, 0), Math.Clamp(take ?? 25, 1, MaxTake));

    public static DecisionItem Of(DecisionTaskRow row, DateTimeOffset now) => new(
        row.Id, row.WorkflowInstanceId, row.WorkflowDefinitionId, row.ReadQuestion().Titles, WaitsFor(row), row.CreatedAt,
        row.DueAt, row.DueAt is { } due && due < now);

    public static string WaitsFor(DecisionTaskRow row)
    {
        if (row.Approvers is not null) return "approvers";
        var assignee = row.Assignee;
        return !string.IsNullOrEmpty(assignee.UserId) ? "user"
            : !string.IsNullOrEmpty(assignee.UnitId) ? "unit"
            : !string.IsNullOrEmpty(assignee.Permission) ? "permission"
            : "nobody";
    }
}

/// <summary>
/// <c>GET /api/elsa/decisions?overdue=&amp;skip=&amp;take=</c>: the tenant's open questions, for whoever holds
/// <c>workflow.run</c> on the whole tenant (the right that manages runs). Everyone else gets 404; answering stays with the
/// assignee (<c>decisions/{id}</c>).
/// </summary>
public sealed class DecisionListEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet("decisions", async (bool? overdue, int? skip, int? take, ITenantContext tenant, IAccessScopes access,
                HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (tenant.TenantId is null) return Results.NotFound();
                if (!(await PressAccess.OfAsync(access, ct)).Run.Tenant) return Results.NotFound();

                // The module's container, in the request's tenant scope: IDecisionBoard is only in the engine's.
                var store = (DecisionStore)http.RequestServices.GetService(typeof(DecisionStore))!;
                var clock = (TimeProvider)http.RequestServices.GetService(typeof(TimeProvider))!;
                var now = clock.GetUtcNow();
                var (from, count) = DecisionListRules.Paging(skip, take);
                var (rows, total) = await store.OpenPageAsync(overdue == true, now, from, count, ct);
                return Results.Json(new DecisionListPage([.. rows.Select(r => DecisionListRules.Of(r, now))], total));
            })
            .RequireAuthorization()
            .WithName("Elsa_OpenDecisions")
            .WithSummary("The tenant's open decision tasks, by kind of assignee, with their due times.");
}
