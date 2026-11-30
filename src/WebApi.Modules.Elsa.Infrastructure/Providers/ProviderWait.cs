using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>How a step that needs a provider waits for it.</summary>
internal static class ProviderWait
{
    private const string WaitingProperty = "provider.waiting";

    /// <summary>
    /// Waits, saying why, and calls <paramref name="retry"/> later. The journal gets a line when the reason changes, not
    /// at every try.
    /// </summary>
    public static void Wait(ActivityExecutionContext context, string reason, TimeSpan after,
        ExecuteActivityDelegate retry, bool expected = false)
    {
        if (context.GetProperty<string>(WaitingProperty) != reason)
        {
            context.SetProperty(WaitingProperty, reason);
            context.AddExecutionLogEntry("Waiting", reason);
            context.JournalData["Waiting"] = reason;
            context.GetRequiredService<ILoggerFactory>().CreateLogger(context.Activity.GetType()).Log(
                expected ? LogLevel.Information : LogLevel.Warning,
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
    }
}
