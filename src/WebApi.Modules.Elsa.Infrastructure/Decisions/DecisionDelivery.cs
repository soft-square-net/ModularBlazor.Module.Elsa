using Elsa.Common.Multitenancy;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Notifications;
using Elsa.Workflows.Notifications;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>Where a task's run is.</summary>
internal enum DecisionRunState
{
    /// <summary>The activity waits for this task.</summary>
    Waiting,
    /// <summary>The run is over.</summary>
    Ended,
    /// <summary>
    /// No wait for the task: the activity is gone, or it asked a moment ago and Elsa has not saved the wait yet.
    /// </summary>
    NotWaiting
}

/// <summary>
/// A run that is over takes its questions back. Elsa tells of no activity when it cancels a run that waits, only saves
/// the run as finished.
/// </summary>
internal sealed class CancelTasksOfEndedRuns(IDecisionBoard board, ITenantAccessor tenant)
    : INotificationHandler<WorkflowInstanceSaved>
{
    public async Task HandleAsync(WorkflowInstanceSaved notification, CancellationToken cancellationToken)
    {
        var instance = notification.WorkflowInstance;
        if (instance.Status != WorkflowStatus.Finished) return;
        var of = instance.TenantId is { Length: > 0 } stored ? stored : tenant.TenantId;
        if (of is not { Length: > 0 }) return;
        await board.InStoreAsync(of, (store, ct) => store.CancelRunAsync(instance.Id, ct), cancellationToken);
    }
}

/// <summary>A cancelled activity of a run that goes on (a race lost to a timer) takes its question back.</summary>
internal sealed class CancelAskedTasks(IDecisionBoard board) : INotificationHandler<ActivityCancelled>
{
    public async Task HandleAsync(ActivityCancelled notification, CancellationToken cancellationToken)
    {
        var context = notification.ActivityExecutionContext;
        await ProviderWait.OverAsync(context); // a cancelled step is stuck no longer
        if (context.Activity is AskUser)
            await board.CancelAsync(AskUser.TenantOf(context), AskUser.TaskIdOf(context), cancellationToken);
        else if (context.Activity is RunDecisionActivity)
            await board.InStoreAsync(AskUser.TenantOf(context), async (store, token) =>
            {
                await store.CancelActivityAsync(context.WorkflowExecutionContext.Id, context.Id, token);
                return true;
            }, cancellationToken);
    }
}

/// <summary>
/// Brings stored answers to their workflows, and takes back questions whose run no longer waits for them. In the
/// engine's container, used through <see cref="ElsaEngine.RunInTenantAsync{T}"/>.
/// <para>
/// An answer is stored first and delivered after: when the delivery fails, or comes before Elsa has saved the wait, the
/// sweep delivers it again. It is delivered once the wait is gone.
/// </para>
/// </summary>
internal sealed class DecisionDelivery(
    IBookmarkStore bookmarks, IWorkflowResumer resumer, IWorkflowInstanceStore instances, IStimulusHasher hasher,
    IDecisionBoard board, ITenantAccessor tenant, TimeProvider clock, IConfiguration settings,
    ILogger<DecisionDelivery> logger)
{
    /// <summary>How long a task may have no wait before that is taken for good (a run saves its waits when it pauses).</summary>
    public const string GraceSetting = "Elsa:Decisions:Grace";
    public const string RetryAfterSetting = "Elsa:Decisions:RetryAfter";
    private const int Batch = 200;

    private TimeSpan Grace => settings.GetValue(GraceSetting, TimeSpan.FromMinutes(5));

    private BookmarkFilter Wait(DecisionTaskRow row) => new()
    {
        Name = AskUserStimulus.BookmarkName,
        Hash = hasher.Hash(AskUserStimulus.BookmarkName, new AskUserStimulus(row.Id)),
        WorkflowInstanceId = row.WorkflowInstanceId
    };

    public async Task<DecisionRunState> StateAsync(DecisionTaskRow row, CancellationToken ct)
    {
        var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = row.WorkflowInstanceId }, ct);
        if (instance?.Status == WorkflowStatus.Finished) return DecisionRunState.Ended;
        return (await bookmarks.FindManyAsync(Wait(row), ct)).Any() ? DecisionRunState.Waiting : DecisionRunState.NotWaiting;
    }

    /// <summary>Whether a task without a wait is old enough for that to be final.</summary>
    public bool IsSettled(DateTimeOffset since) => clock.GetUtcNow() - since >= Grace;

    /// <summary>Resumes the answered task's activity and notes it once the wait is gone.</summary>
    public async Task DeliverAsync(DecisionTaskRow row, CancellationToken ct)
    {
        var state = await StateAsync(row, ct);
        if (state == DecisionRunState.Waiting)
        {
            await resumer.ResumeAsync(Wait(row), cancellationToken: ct);
            state = await StateAsync(row, ct);
            if (state == DecisionRunState.Waiting) return; // another time
        }
        else if (state == DecisionRunState.NotWaiting && !IsSettled(row.ClosedAt!.Value))
        {
            return; // the wait may not be saved yet
        }

        await board.InStoreAsync(tenant.TenantId!, async (store, token) =>
        {
            await store.MarkDeliveredAsync(row.Id, token);
            return true;
        }, ct);
    }

    /// <summary>The current tenant's unsettled tasks. One that fails does not stop the others.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        await RewriteUnitsAsync(ct);

        var now = clock.GetUtcNow();
        var answeredBefore = now - settings.GetValue(RetryAfterSetting, TimeSpan.FromSeconds(10));
        foreach (var row in await board.InStoreAsync(tenant.TenantId!,
                     (store, token) => store.UndeliveredAsync(answeredBefore, Batch, token), ct))
            await TryAsync(row, () => DeliverAsync(row, ct));

        var after = "";
        while (true)
        {
            var page = await board.InStoreAsync(tenant.TenantId!,
                (store, token) => store.OpenAsync(now - Grace, after, Batch, token), ct);
            foreach (var row in page)
                await TryAsync(row, async () =>
                {
                    // The run ended or went on without telling (deleted, or changed through Elsa's API).
                    if (await StateAsync(row, ct) != DecisionRunState.Waiting)
                        await board.CancelAsync(tenant.TenantId!, row.Id, ct);
                });
            if (page.Count < Batch) return;
            after = page[^1].Id;
        }
    }

    /// <summary>Open questions nobody could be found for, because of how their unit is written.</summary>
    private async Task RewriteUnitsAsync(CancellationToken ct)
    {
        var after = "";
        while (true)
        {
            var page = await board.InStoreAsync(tenant.TenantId!,
                (store, token) => store.OpenWithDashedUnitAsync(after, Batch, token), ct);
            foreach (var row in page)
                await TryAsync(row, () => board.InStoreAsync(tenant.TenantId!,
                    (store, token) => store.RewriteUnitAsync(row.Id, token), ct));
            if (page.Count < Batch) return;
            after = page[^1].Id;
        }
    }

    private async Task TryAsync(DecisionTaskRow row, Func<Task> settle)
    {
        try
        {
            await settle();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Decision task {TaskId} of workflow instance {InstanceId} could not be settled.",
                row.Id, row.WorkflowInstanceId);
        }
    }
}

/// <summary>Runs <see cref="DecisionDelivery.SweepAsync"/> for each active tenant.</summary>
internal sealed class DecisionSweeperService(
    IElsaRunner engine, ITenantDirectory directory, IConfiguration settings, ILogger<DecisionSweeperService> logger)
    : BackgroundService
{
    public const string IntervalSetting = "Elsa:Decisions:SweepInterval";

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
                        await engine.RunInTenantAsync(tenant.Id, async (services, ct) =>
                        {
                            await ((DecisionDelivery)services.GetService(typeof(DecisionDelivery))!).SweepAsync(ct);
                            return true;
                        }, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "The decision sweep for tenant {Tenant} failed.", tenant.Id);
                    }
                }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
