using Carter;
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
using soft.square.net.WebApi.Contracts.Tenancy;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>
/// A run as someone who may see its record sees it: what happened and when. <b>Nothing else</b> goes into it: no
/// definition, no workflow state or variables, no activity inputs or outputs, no error texts, no names of people and no
/// choices made. Elsa's own viewer, which shows all of that, stays for holders of a workflow permission.
/// </summary>
public sealed record RunTimeline(string RunId, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    IReadOnlyList<RunTimelineStep> Steps, bool Truncated);

/// <param name="Name">The activity's name in the workflow; null when it has none.</param>
/// <param name="Kind">What kind of activity it is, as the designer's toolbox calls it (<c>Ask user</c>).</param>
/// <param name="Status"><c>waiting</c>, <c>running</c>, <c>completed</c>, <c>cancelled</c> or <c>faulted</c>.</param>
public sealed record RunTimelineStep(string? Name, string Kind, string Status, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);

/// <summary>Reads a run's trimmed timeline. In the engine's container, used through the engine, as one tenant.</summary>
internal sealed class RunTimelineReader(
    IWorkflowInstanceStore instances, IActivityExecutionStore executions, IActivityRegistry activities)
{
    public const int MaxSteps = 500;

    public async Task<RunTimeline?> ReadAsync(string runId, CancellationToken ct)
    {
        if (await instances.FindAsync(new WorkflowInstanceFilter { Id = runId }, ct) is not { } instance) return null;

        // The summaries leave an execution's inputs, outputs and state in the database.
        var records = await executions.FindManySummariesAsync(
            new ActivityExecutionRecordFilter { WorkflowInstanceId = runId }, ct);
        var steps = records
            .Where(r => !IsStructure(r))
            .OrderBy(r => r.StartedAt)
            .Select(r => new RunTimelineStep(
                string.IsNullOrWhiteSpace(r.ActivityName) ? null : r.ActivityName, Kind(r), Status(r), r.StartedAt, r.CompletedAt))
            .ToList();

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
            steps.Take(MaxSteps).ToList(), steps.Count > MaxSteps);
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

                var timeline = await engine.RunInTenantAsync(tenantId,
                    (services, token) => services.GetRequiredService<RunTimelineReader>().ReadAsync(runId, token), ct);
                return timeline is null ? Results.NotFound() : Results.Ok(timeline);
            })
            .RequireAuthorization()
            .Produces<RunTimeline>()
            .WithName("Elsa_RunTimeline")
            .WithSummary("What happened in a run and when, for a caller who may see the run's record. No definition, state, inputs or outputs.");

    internal static bool Trusted(IConfiguration settings, string module) =>
        (settings[ModulesSetting] ?? "content")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Contains(module, StringComparer.Ordinal);
}
