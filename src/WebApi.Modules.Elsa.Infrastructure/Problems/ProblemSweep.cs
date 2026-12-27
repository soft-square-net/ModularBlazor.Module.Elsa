using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <summary>Where a record's run is, as Elsa stored it.</summary>
internal sealed record RunLook(bool Exists, bool Failed, bool Over, string? WorkflowName);

/// <summary>
/// Looks over one tenant's record runs and keeps their problems and the contacts' items right. It reads what is stored,
/// so it does not depend on being told: failures it finds in Elsa's saved runs, and approvals nobody may give in the
/// open questions and the tenant's grants. Stuck steps and starts note themselves as they try
/// (<see cref="ProviderWait"/>, <see cref="RecordRuns"/>). In the module's container, in the tenant's scope.
/// </summary>
internal sealed class ProblemSweep(
    WorkflowEventsDbContext db, ProblemStore problems, IElsaRunner engine, IGrantStore grants, TimeProvider clock,
    IConfiguration settings, ILogger<ProblemSweep> logger)
{
    /// <summary>How long a step or a start may be stuck before it is a problem someone is told of.</summary>
    public const string AfterSetting = "Elsa:Problems:After";
    private const int Batch = 200;

    private TimeSpan After => settings.GetValue(AfterSetting, TimeSpan.FromMinutes(15));

    private TimeSpan Grace => settings.GetValue(DecisionDelivery.GraceSetting, TimeSpan.FromMinutes(5));

    public async Task SweepAsync(string tenantId, CancellationToken ct)
    {
        await RunsAsync(tenantId, ct);
        await NewsroomRunsAsync(tenantId, ct);
        await ApprovalsAsync(ct);
        await problems.RaiseDueAsync(After, ct);
        await problems.AlertAsync(ct);
    }

    /// <summary>How far back a post's run is looked at for a failure: older ones are over or long since seen to.</summary>
    private static readonly TimeSpan NewsroomLookback = TimeSpan.FromDays(30);

    /// <summary>
    /// The posts' newsroom runs have no record-run row (they are bound to their post instead), so the sweep above never
    /// sees them. A recent one that failed is a problem like any other: its contacts are told in "My work", and the
    /// problem is once only, so a failure someone marked handled does not come back.
    /// </summary>
    private async Task NewsroomRunsAsync(string tenantId, CancellationToken ct)
    {
        var since = clock.GetUtcNow() - NewsroomLookback;
        var bindings = await db.Set<RunBindingRow>().AsNoTracking()
            .Where(b => b.CreatedAt > since)
            .OrderByDescending(b => b.CreatedAt).Take(Batch)
            .ToListAsync(ct);
        if (bindings.Count == 0) return;
        var keys = bindings.Select(b => ProblemStore.FailedKey(b.InstanceId)).ToList();
        var seen = (await db.Set<WorkflowProblemRow>().AsNoTracking().Where(p => keys.Contains(p.Key)).Select(p => p.Key).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var binding in bindings.Where(b => !seen.Contains(ProblemStore.FailedKey(b.InstanceId))))
            await TryAsync(binding.InstanceId, async () =>
            {
                var look = await engine.RunInTenantAsync(tenantId, (services, token) => LookNewsroomAsync(services, binding.InstanceId, token), ct);
                if (look is not { Failed: true }) return;
                await problems.ObserveAsync(new ProblemSeen(ProblemStore.FailedKey(binding.InstanceId), ProblemKinds.Failed,
                    ProblemReasons.StepFailed, "content", $"content:post:{binding.PostId}")
                {
                    DefinitionId = binding.DefinitionId, InstanceId = binding.InstanceId
                }, atOnce: true, ct, look.WorkflowName);
            });
    }

    private static async Task<RunLook?> LookNewsroomAsync(IServiceProvider services, string instanceId, CancellationToken ct)
    {
        var instance = await services.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }, ct);
        if (instance is null) return null;
        var faulted = instance.SubStatus == WorkflowSubStatus.Faulted || instance.WorkflowState.Incidents.Count > 0;
        return new RunLook(true, faulted, instance.Status == WorkflowStatus.Finished, null);
    }

    private async Task RunsAsync(string tenantId, CancellationToken ct)
    {
        var after = "";
        while (true)
        {
            var page = await db.Set<RecordRunRow>().AsNoTracking()
                .Where(r => r.OverAt == null && string.Compare(r.InstanceId, after) > 0)
                .OrderBy(r => r.InstanceId)
                .Take(Batch)
                .ToListAsync(ct);
            foreach (var run in page)
                await TryAsync(run.InstanceId, () => RunAsync(tenantId, run, ct));
            if (page.Count < Batch) return;
            after = page[^1].InstanceId;
        }
    }

    private async Task RunAsync(string tenantId, RecordRunRow run, CancellationToken ct)
    {
        var look = await engine.RunInTenantAsync(tenantId, (services, token) => LookAsync(services, run, token), ct);
        var starts = await problems.OpenOfAsync(ProblemKinds.Start, run.Module, run.Record, ct);
        if (!look.Exists)
        {
            // The binding is stored just before the run is made: a young one, or one whose start is being retried,
            // may still get its run.
            if (clock.GetUtcNow() - run.CreatedAt < Grace || starts.Any(s => s.Occurrence == run.Occurrence)) return;
        }
        else
        {
            // This start worked, or a later one of the record did.
            foreach (var start in starts.Where(s => s.Occurrence == run.Occurrence || run.CreatedAt > s.Since))
                await problems.CloseAsync(start.Key, ct);
        }

        if (look.Failed)
            await problems.ObserveAsync(new ProblemSeen(ProblemStore.FailedKey(run.InstanceId), ProblemKinds.Failed,
                ProblemReasons.StepFailed, run.Module, run.Record)
            {
                DefinitionId = run.DefinitionId, InstanceId = run.InstanceId
            }, atOnce: true, ct, look.WorkflowName);
        // A workflow that carries on after a failure may still wait: only a run that is over loses its other problems.
        if (look.Exists && !look.Over)
        {
            await NameAsync(run.InstanceId, look.WorkflowName, ct);
            return;
        }

        await problems.CloseRunAsync(run.InstanceId, ct);
        await db.Set<RecordRunRow>().Where(r => r.InstanceId == run.InstanceId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.OverAt, clock.GetUtcNow()), ct);
    }

    private static async Task<RunLook> LookAsync(IServiceProvider services, RecordRunRow run, CancellationToken ct)
    {
        var instance = await services.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = run.InstanceId }, ct);
        if (instance is null) return new RunLook(false, false, true, null);
        var faulted = instance.SubStatus == WorkflowSubStatus.Faulted;
        var definition = await services.GetRequiredService<IWorkflowDefinitionStore>()
            .FindAsync(new WorkflowDefinitionFilter
            {
                DefinitionId = run.DefinitionId,
                VersionOptions = VersionOptions.SpecificVersion(run.DefinitionVersion)
            }, ct);
        return new RunLook(true, faulted || instance.WorkflowState.Incidents.Count > 0,
            faulted || instance.Status == WorkflowStatus.Finished, definition?.Name);
    }

    /// <summary>A problem noted by a step has no workflow name yet.</summary>
    private async Task NameAsync(string instanceId, string? name, CancellationToken ct)
    {
        if (name is null) return;
        await db.Set<WorkflowProblemRow>()
            .Where(p => p.InstanceId == instanceId && p.WorkflowName == null)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.WorkflowName, name), ct);
    }

    /// <summary>Open questions for a record's approvers that nobody may answer now, and those someone may again.</summary>
    private async Task ApprovalsAsync(CancellationToken ct)
    {
        if (!ApproverSupport.Available) return;
        var nobody = new HashSet<string>(StringComparer.Ordinal);
        var unsure = new HashSet<string>(StringComparer.Ordinal);
        var after = "";
        while (true)
        {
            var page = await db.Set<DecisionTaskRow>().AsNoTracking()
                .Where(t => t.State == DecisionTaskState.Open && t.Approvers != null && string.Compare(t.Id, after) > 0)
                .OrderBy(t => t.Id)
                .Take(Batch)
                .ToListAsync(ct);
            foreach (var task in page)
            {
                var key = ProblemStore.NobodyKey(task.Id);
                if (!await TryAsync(task.WorkflowInstanceId, async () =>
                    {
                        var run = await db.Set<RecordRunRow>().AsNoTracking()
                            .FirstOrDefaultAsync(r => r.InstanceId == task.WorkflowInstanceId, ct);
                        if (run is null ||
                            !await RecordApproverRules.NobodyAsync(task.Approvers!, grants, clock.GetUtcNow(), ct))
                            return;
                        nobody.Add(key);
                        await problems.ObserveAsync(new ProblemSeen(key, ProblemKinds.Nobody,
                            ProblemReasons.NobodyMayApprove, run.Module, run.Record)
                        {
                            DefinitionId = run.DefinitionId, InstanceId = run.InstanceId
                        }, atOnce: true, ct);
                        await NameAsync(run.InstanceId, await engine.RunInTenantAsync(task.TenantId,
                            async (services, token) => (await LookAsync(services, run, token)).WorkflowName, ct), ct);
                    }))
                    unsure.Add(key);
            }

            if (page.Count < Batch) break;
            after = page[^1].Id;
        }

        // Answered, taken back, or someone may approve now.
        foreach (var problem in await problems.OpenOfKindAsync(ProblemKinds.Nobody, ct))
            if (!nobody.Contains(problem.Key) && !unsure.Contains(problem.Key))
                await problems.CloseAsync(problem.Key, ct);
    }

    private async Task<bool> TryAsync(string instanceId, Func<Task> look)
    {
        try
        {
            await look();
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            logger.LogWarning(exception, "The problems of workflow instance {InstanceId} could not be looked over.",
                instanceId);
            return false;
        }
    }
}

/// <summary>Runs <see cref="ProblemSweep.SweepAsync"/> for each active tenant.</summary>
internal sealed class ProblemSweeperService(
    IServiceProvider module, ITenantDirectory directory, IConfiguration settings, ILogger<ProblemSweeperService> logger)
    : BackgroundService
{
    public const string IntervalSetting = "Elsa:Problems:SweepInterval";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(settings.GetValue(IntervalSetting, TimeSpan.FromSeconds(30)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var tenant in directory.All.Where(t => t.IsActive).ToArray())
                {
                    try
                    {
                        await using var scope = module.CreateTenantScope(tenant.Id);
                        await ActivatorUtilities.CreateInstance<ProblemSweep>(scope.ServiceProvider)
                            .SweepAsync(tenant.Id, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "The problem sweep for tenant {Tenant} failed.", tenant.Id);
                    }
                }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
