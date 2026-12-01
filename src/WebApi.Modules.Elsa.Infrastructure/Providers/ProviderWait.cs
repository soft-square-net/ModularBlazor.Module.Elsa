using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>How a step that needs a provider waits for it.</summary>
internal static class ProviderWait
{
    private const string WaitingProperty = "provider.waiting";
    private const string StuckProperty = "provider.stuck";

    /// <summary>
    /// Waits, saying why, and calls <paramref name="retry"/> later. The journal gets a line when the reason changes, not
    /// at every try.
    /// </summary>
    /// <param name="problem">
    /// Why the wait is not a normal one (<see cref="ProblemReasons"/>): it becomes a problem someone is told of when it
    /// lasts. Null for a normal wait, which also ends a problem noted before.
    /// </param>
    public static async ValueTask WaitAsync(ActivityExecutionContext context, string reason, TimeSpan after,
        ExecuteActivityDelegate retry, string? problem)
    {
        if (context.GetProperty<string>(WaitingProperty) != reason)
        {
            context.SetProperty(WaitingProperty, reason);
            context.AddExecutionLogEntry("Waiting", reason);
            context.JournalData["Waiting"] = reason;
            context.GetRequiredService<ILoggerFactory>().CreateLogger(context.Activity.GetType()).Log(
                problem is null ? LogLevel.Information : LogLevel.Warning,
                "Workflow instance {InstanceId} waits at {Activity}: {Reason}",
                context.WorkflowExecutionContext.Id, context.Activity.Type, reason);
        }

        foreach (var timer in context.Bookmarks.Where(b => b.Name == SchedulingStimulusNames.Delay).ToArray())
            context.WorkflowExecutionContext.Bookmarks.Remove(timer);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = SchedulingStimulusNames.Delay,
            Stimulus = new DelayPayload(context.GetRequiredService<TimeProvider>().GetUtcNow() + after),
            Callback = retry,
            AutoComplete = false
        });

        if (problem is null) await OverAsync(context);
        else await StuckAsync(context, problem);
    }

    /// <summary>The step goes on, or waits as it should: a problem of its waiting is over.</summary>
    public static async ValueTask OverAsync(ActivityExecutionContext context)
    {
        if (!context.GetProperty<bool>(StuckProperty)) return;
        if (await NoteAsync(context, (_, store, token) => store.CloseAsync(KeyOf(context), token)))
            context.SetProperty(StuckProperty, false);
    }

    private static async ValueTask StuckAsync(ActivityExecutionContext context, string problem)
    {
        context.SetProperty(StuckProperty, true);
        await NoteAsync(context, (run, store, token) => store.ObserveAsync(
            new ProblemSeen(KeyOf(context), ProblemKinds.Waiting, problem, run.Module, run.Record)
            {
                DefinitionId = run.DefinitionId, InstanceId = run.InstanceId
            }, atOnce: false, token));
    }

    private static string KeyOf(ActivityExecutionContext context) =>
        ProblemStore.WaitKey(context.WorkflowExecutionContext.Id, context.Id);

    /// <summary>Never fails the step: the next try notes it again.</summary>
    private static async ValueTask<bool> NoteAsync(ActivityExecutionContext context,
        Func<RecordRunRow, ProblemStore, CancellationToken, Task> note)
    {
        try
        {
            var tenant = context.GetRequiredService<ITenantAccessor>().TenantId!;
            if (await context.GetRequiredService<IProviderBoard>().FindRunAsync(tenant,
                    context.WorkflowExecutionContext.Id, context.CancellationToken) is not { } run)
                return true;
            await context.GetRequiredService<IProblemBoard>()
                .InStoreAsync(tenant, (store, token) => note(run, store, token), context.CancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            context.GetRequiredService<ILoggerFactory>().CreateLogger(context.Activity.GetType()).LogWarning(exception,
                "A problem of workflow instance {InstanceId} could not be noted.", context.WorkflowExecutionContext.Id);
            return false;
        }
    }
}
