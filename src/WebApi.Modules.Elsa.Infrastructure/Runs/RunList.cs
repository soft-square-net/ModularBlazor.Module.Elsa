using Carter;
using Elsa.Workflows;
using Elsa.Workflows.Management.Filters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>One post's run in the admin list.</summary>
/// <param name="Status"><c>running</c>, <c>waiting</c>, <c>completed</c>, <c>cancelled</c> or <c>faulted</c>.</param>
/// <param name="State">The post project's state in NewsRoom (<see cref="ProjectStates"/>); null when NewsRoom did not
/// answer for it.</param>
public sealed record RunListItem(
    string RunId, Guid ProjectId, int PostId, string PressId, Guid SectionId, string DefinitionId, string Status,
    string? State, DateTimeOffset StartedAt, DateTimeOffset? EndsAt);

/// <param name="Total">How many runs match, among the newest <see cref="RunLister.Window"/> the filters left.</param>
/// <param name="Truncated">There were more runs than the window: older ones are not looked at.</param>
/// <param name="StatesKnown">False when NewsRoom could not be asked for some project's state.</param>
public sealed record RunListPage(IReadOnlyList<RunListItem> Items, int Total, bool Truncated, bool StatesKnown);

/// <summary>What a caller asked for. All filters are optional and combine with AND.</summary>
/// <param name="ShiftId">Runs of posts whose unit is the one this shift belongs to (the shift's unit is the post's
/// Section, as the run's workflow reads it).</param>
public sealed record RunListQuery(string? State, string? Status, int? ShiftId, int Skip, int Take)
{
    public const int MaxTake = 100;

    public static readonly IReadOnlyList<string> Statuses = ["running", "waiting", "completed", "cancelled", "faulted"];

    public static RunListQuery Of(string? state, string? status, int? shiftId, int? skip, int? take) => new(
        Clean(state), Clean(status)?.ToLowerInvariant(), shiftId is > 0 ? shiftId : null,
        Math.Max(skip ?? 0, 0), Math.Clamp(take ?? 25, 1, MaxTake));

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Whether the filters are well formed: a known status, a known state.</summary>
    public bool IsValid =>
        (Status is null || Statuses.Contains(Status)) &&
        (State is null || KnownStates.Any(s => ProjectStates.Is(s, State)));

    public static readonly IReadOnlyList<string> KnownStates =
    [
        ProjectStates.Approved, ProjectStates.NeedsModeration, ProjectStates.InProduction, ProjectStates.ReadyForDesk,
        ProjectStates.Scheduled, ProjectStates.Published, ProjectStates.Killed
    ];
}

/// <summary>The rules that decide what a run list shows, free of any store.</summary>
internal static class RunListRules
{
    /// <summary>May the caller see runs of this press: workflow.view on the tenant, or on that press.</summary>
    public static bool MaySee(PressScope view, string pressId) => view.Tenant || view.Presses.Contains(pressId);

    public static bool HasAnyRight(PressScope view) => view.Tenant || view.Presses.Count > 0;

    public static bool Matches(RunListQuery query, string status, string? state) =>
        (query.Status is null || query.Status == status) &&
        (query.State is null || (state is not null && ProjectStates.Is(state, query.State)));

    public static string StatusOf(WorkflowSubStatus sub) => sub switch
    {
        WorkflowSubStatus.Finished => "completed",
        WorkflowSubStatus.Cancelled => "cancelled",
        WorkflowSubStatus.Faulted => "faulted",
        WorkflowSubStatus.Suspended => "waiting",
        _ => "running"
    };
}

/// <summary>Lists the tenant's post runs: from the run bindings, with Elsa's status and NewsRoom's project state.</summary>
internal static class RunLister
{
    /// <summary>How many of the newest runs the filters leave are looked at.</summary>
    public const int Window = 200;

    private const int Parallel = 8;

    /// <param name="services">The tenant's engine container, where the run bindings, Elsa's store and the other modules'
    /// ports are.</param>
    /// <returns>Null when the caller has no workflow.view at all (the route answers 404).</returns>
    public static async Task<RunListPage?> ListAsync(
        IServiceProvider services, string tenantId, PressAccess access, RunListQuery query, CancellationToken ct)
    {
        var bindings = services.GetRequiredService<IRunBindings>();
        var shifts = services.GetRequiredService<ShiftsModuleApi>();
        var projects = services.GetRequiredService<INewsRoomProjects>();
        var view = access.View;
        if (!RunListRules.HasAnyRight(view)) return null;

        Guid? section = null;
        if (query.ShiftId is { } shiftId)
        {
            // A shift of no unit, or one Shifts does not know, has no posts.
            if (await shifts.ShiftAsync(shiftId, ct) is not { UnitId: { } unit }) return new([], 0, false, true);
            section = unit;
        }

        var rows = await bindings.InStoreAsync(tenantId,
            (store, token) => store.PostRunsAsync(section, view.Tenant ? null : view.Presses.ToArray(), Window + 1, token), ct);
        var truncated = rows.Count > Window;
        rows = [.. rows.Take(Window).Where(r => RunListRules.MaySee(view, r.PressId))];
        if (rows.Count == 0) return new([], 0, truncated, true);

        var found = await services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowInstanceStore>().FindManyAsync(
            new WorkflowInstanceFilter { Ids = rows.Select(r => r.InstanceId).ToArray() }, ct);
        var statuses = found.ToDictionary(i => i.Id, i => RunListRules.StatusOf(i.SubStatus));

        // The project state is only asked for what the other filters leave, once for each project.
        var candidates = rows.Where(r => statuses.ContainsKey(r.InstanceId) &&
                                         (query.Status is null || statuses[r.InstanceId] == query.Status)).ToList();
        var states = new Dictionary<Guid, string?>();
        var known = true;
        using (var gate = new SemaphoreSlim(Parallel))
        {
            await Task.WhenAll(candidates.Select(r => r.ProjectId).Distinct().Select(async id =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var state = (await projects.GetAsync(id, ct))?.State;
                    lock (states) states[id] = state;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    known = false;
                    lock (states) states[id] = null;
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        var all = candidates
            .Select(r => new RunListItem(r.InstanceId, r.ProjectId, r.PostId, r.PressId, r.SectionId, r.DefinitionId,
                statuses[r.InstanceId], states.GetValueOrDefault(r.ProjectId), r.CreatedAt, r.EndsAt))
            .Where(i => RunListRules.Matches(query, i.Status, i.State))
            .ToList();
        return new RunListPage([.. all.Skip(query.Skip).Take(query.Take)], all.Count, truncated, known);
    }
}

/// <summary>
/// <c>GET /api/elsa/runs?state=&amp;status=&amp;shiftId=&amp;skip=&amp;take=</c>: the tenant's post runs for whoever holds
/// <c>workflow.view</c>, limited to the presses that right covers. Anyone else gets 404, so nothing tells that runs exist.
/// </summary>
public sealed class RunListEndpoints : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet("runs", async (string? state, string? status, int? shiftId, int? skip, int? take,
                ITenantContext tenant, IAccessScopes access, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                if (tenant.TenantId is not { } tenantId) return Results.NotFound();
                var query = RunListQuery.Of(state, status, shiftId, skip, take);
                if (!query.IsValid) return Results.Problem("Unknown state or status.", statusCode: 400);

                var engine = (IElsaRunner)http.RequestServices.GetService(typeof(IElsaRunner))!;
                var press = await PressAccess.OfAsync(access, ct);
                var page = await engine.RunInTenantAsync(tenantId,
                    (services, token) => RunLister.ListAsync(services, tenantId, press, query, token), ct);
                return page is null ? Results.NotFound() : Results.Json(page);
            })
            .RequireAuthorization()
            .WithName("Elsa_Runs")
            .WithSummary("The post runs of the tenant, filtered by the post's state, the run's status and a running shift.");
}
