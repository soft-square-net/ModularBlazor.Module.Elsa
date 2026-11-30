using Carter;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>
/// A run as someone who may see its record sees it: what happened, when, and when it is due. <b>Nothing else</b> goes
/// into it: no definition, no workflow state or variables, no activity inputs or outputs, no error texts, no names of
/// people (nor whom a step waits for) and no choices made. Elsa's own viewer, which shows all of that, stays for holders
/// of a workflow permission. A field is added only when it was decided that everyone who may see the record may see it.
/// </summary>
/// <param name="EndsAt">When the record the run works on is due, as the run was started with; null when it was given no
/// end.</param>
/// <param name="Diagram">Whether <i>this caller</i> may open Elsa Studio's viewer of the run: they hold the workflow
/// rights Elsa's API asks of the viewer for this run and its workflow, and this deployment serves Studio.</param>
public sealed record RunTimeline(string RunId, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    IReadOnlyList<RunTimelineStep> Steps, bool Truncated, DateTimeOffset? EndsAt = null, bool Diagram = false);

/// <param name="Name">The name a workflow's author gave the step. Null when it has none, or only an internal one: a name
/// of a workflow that ships with the module, or the one Studio makes up (<see cref="RunStepNames"/>).</param>
/// <param name="Type">The activity's type name (<c>SoftSquare.Newsroom.AskToReview</c>): the same in every language,
/// for a client to translate the built-in ones.</param>
/// <param name="Kind">What kind of activity it is, as the designer's toolbox calls it (<c>Ask user</c>).</param>
/// <param name="Status"><c>waiting</c>, <c>running</c>, <c>completed</c>, <c>cancelled</c> or <c>faulted</c>.</param>
/// <param name="DueAt">For a waiting step with an open question: when its answer is due.</param>
public sealed record RunTimelineStep(string? Name, string Type, string Kind, string Status, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt, DateTimeOffset? DueAt = null);

/// <summary>Reads a run's trimmed timeline. In the engine's container, used through the engine, as one tenant.</summary>
internal sealed class RunTimelineReader(
    IWorkflowInstanceStore instances, IActivityExecutionStore executions, IActivityRegistry activities,
    IDecisionBoard decisions, IRunBindings bindings, ITenantAccessor tenant, ShippedWorkflowCatalog shipped,
    ElsaPressDefinitions definitions)
{
    public const int MaxSteps = 500;

    /// <param name="viewer">The caller's workflow grants, when the timeline should say whether they may open the
    /// diagram; without them it says they may not.</param>
    public async Task<RunTimeline?> ReadAsync(string runId, CancellationToken ct, RunViewer? viewer = null)
    {
        if (await instances.FindAsync(new WorkflowInstanceFilter { Id = runId }, ct) is not { } instance) return null;

        // The summaries leave an execution's inputs, outputs and state in the database.
        var records = await executions.FindManySummariesAsync(
            new ActivityExecutionRecordFilter { WorkflowInstanceId = runId }, ct);
        var ordered = records.Where(r => !IsStructure(r)).OrderBy(r => r.StartedAt).ToList();
        var tenantId = tenant.TenantId!;
        var due = ordered.Any(r => Status(r) == "waiting")
            ? await decisions.InStoreAsync(tenantId, (store, token) => store.OpenDueAsync(runId, token), ct)
            : null;
        var names = RunStepNames.Of(shipped);
        var steps = ordered
            .Select(r =>
            {
                var state = Status(r);
                DateTimeOffset? dueAt = state == "waiting" && due is not null && due.TryGetValue(r.Id, out var at) ? at : null;
                return new RunTimelineStep(names.Shown(r.ActivityType, r.ActivityName), r.ActivityType, Kind(r), state,
                    r.StartedAt, r.CompletedAt, dueAt);
            })
            .ToList();
        var binding = await bindings.FindAsync(tenantId, runId, ct);

        var finished = instance.Status == WorkflowStatus.Finished;
        var status = instance.SubStatus switch
        {
            WorkflowSubStatus.Finished => "completed",
            WorkflowSubStatus.Cancelled => "cancelled",
            WorkflowSubStatus.Faulted => "faulted",
            WorkflowSubStatus.Suspended => "waiting",
            _ => "running"
        };
        return new RunTimeline(runId, status, instance.CreatedAt, finished ? instance.FinishedAt : null,
            steps.Take(MaxSteps).ToList(), steps.Count > MaxSteps, binding?.EndsAt,
            viewer is not null && await DiagramAsync(viewer, instance.DefinitionId, binding?.PressId, ct));
    }

    private async Task<bool> DiagramAsync(RunViewer viewer, string definitionId, string? runPress, CancellationToken ct)
    {
        var versions = await definitions.VersionsAsync(definitionId, ct);
        return RunViewerRights.MayDraw(viewer, runPress,
            ElsaPressDefinitions.LabelOf(versions), shipped.AreShipped(versions));
    }

    /// <summary>Containers (the workflow itself, a flowchart, a sequence) are how it is drawn, not what happened.</summary>
    private bool IsStructure(ActivityExecutionRecordSummary record) =>
        Descriptor(record)?.IsContainer == true ||
        record.ActivityType is "Elsa.Workflow" or "Elsa.Flowchart" or "Elsa.Sequence";

    private ActivityDescriptor? Descriptor(ActivityExecutionRecordSummary record) =>
        activities.Find(record.ActivityType, record.ActivityTypeVersion) ?? activities.Find(record.ActivityType);

    private string Kind(ActivityExecutionRecordSummary record) =>
        Descriptor(record) is { DisplayName: { Length: > 0 } name }
            ? name
            : record.ActivityType[(record.ActivityType.LastIndexOf('.') + 1)..];

    private static string Status(ActivityExecutionRecordSummary record) => record.Status switch
    {
        ActivityStatus.Completed => "completed",
        ActivityStatus.Canceled => "cancelled",
        ActivityStatus.Faulted => "faulted",
        _ => record.HasBookmarks ? "waiting" : "running"
    };
}

/// <summary>
/// <c>GET /api/elsa/runs/{runId}/timeline?record=content:post:42</c>. No workflow permission: the caller must be able to
/// see the record, and the run must be the record's, both as the record's own module says
/// (<see cref="IRunRecordAccess"/>). Everything else is 404, so nothing here tells whether a run exists.
/// <para>
/// The caller names the record, so only modules this module trusts to answer for one are asked:
/// <c>Elsa:Timeline:RecordModules</c>, comma-separated, <c>content</c> unless set.
/// </para>
/// </summary>
public sealed class RunTimelineEndpoints : ICarterModule
{
    public const string ModulesSetting = "Elsa:Timeline:RecordModules";

    public void AddRoutes(IEndpointRouteBuilder app) =>
        app.MapGet("runs/{runId}/timeline", async (string runId, string? record, ITenantContext tenant,
                HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                var settings = (IConfiguration)http.RequestServices.GetService(typeof(IConfiguration))!;
                var access = (IRunRecordAccess)http.RequestServices.GetService(typeof(IRunRecordAccess))!;
                var engine = (IElsaRunner)http.RequestServices.GetService(typeof(IElsaRunner))!;

                if (tenant.TenantId is not { } tenantId || !RunRecordRef.IsSafeId(runId) ||
                    !RunRecordRef.TryParse(record, out var of) || !Trusted(settings, of.Module) ||
                    !await access.MayViewRunAsync(of, runId, ct))
                    return Results.NotFound();

                var viewer = http.RequestServices.GetService(typeof(IAccessScopes)) is IAccessScopes scopes
                    ? new RunViewer(await PressAccess.OfAsync(scopes, ct),
                        settings.GetValue(ElsaPressFilter.Setting, false))
                    : null;
                var timeline = await engine.RunInTenantAsync(tenantId,
                    (services, token) => services.GetRequiredService<RunTimelineReader>().ReadAsync(runId, token, viewer),
                    ct);
                if (timeline is null) return Results.NotFound();
                // Studio is only asked after for someone who may open the diagram; where it is not served, nobody may.
                if (timeline.Diagram && !(http.RequestServices.GetService(typeof(IElsaStudio)) is IElsaStudio studio &&
                                          await studio.IsServedAsync(ct)))
                    timeline = timeline with { Diagram = false };
                return Results.Ok(timeline);
            })
            .RequireAuthorization()
            .Produces<RunTimeline>()
            .WithName("Elsa_RunTimeline")
            .WithSummary("What happened in a run, when, and what is due, for a caller who may see the run's record. No definition, state, inputs or outputs.");

    internal static bool Trusted(IConfiguration settings, string module) =>
        (settings[ModulesSetting] ?? "content")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Contains(module, StringComparer.Ordinal);
}
