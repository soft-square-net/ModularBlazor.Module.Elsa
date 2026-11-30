using System.ComponentModel;
using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>The type names of the activities made from providers' declarations.</summary>
internal static class ProviderTypes
{
    public const string Prefix = "SoftSquare.Providers.";
    public const string ActionPrefix = Prefix + "Actions.";
    public const string SignalPrefix = Prefix + "Signals.";
    public const string Category = "Providers";

    /// <summary>The activity descriptor's note of its domain.</summary>
    public const string DomainProperty = "softsquare.domain";

    public static string Action(string module, string key) => $"{ActionPrefix}{module}.{key}";

    public static string Signal(string module, string key) => $"{SignalPrefix}{module}.{key}";

    /// <summary>Module and key of a type name; neither may have a dot.</summary>
    public static (string Module, string Key)? Parse(string type, string prefix) =>
        type.StartsWith(prefix, StringComparison.Ordinal) &&
        type[prefix.Length..].Split('.') is [{ Length: > 0 } module, { Length: > 0 } key]
            ? (module, key)
            : null;

    /// <summary>
    /// The input made from one field of a declared schema. Elsa writes input names in camel case, which drops '_' and
    /// '-' and capitalizes what follows, so both are written otherwise; no field name has '.' or '+'.
    /// </summary>
    public static string InputName(string field) => "in:" + field.Replace('_', '.').Replace('-', '+');
}

/// <summary>
/// A step made from a provider's declaration. It runs only in a run that a provider's notice started, for the record
/// that run is bound to: it has no input for a record, a domain or an address.
/// <para>
/// While its provider cannot be used (not listed, no identity, removed, not answering) it waits and says why. It never
/// ends without the provider's answer, so a run never skips it.
/// </para>
/// </summary>
public abstract class ProviderActivity : Activity
{
    public const string RetrySetting = "Elsa:ProviderRetryDelay";
    public const string RecheckSetting = "Elsa:ProviderRecheckInterval";

    // Elsa 3.9.0's name for the input that marks an activity reached through a loop's backward connection.
    private const string BackwardInput = "BackwardConnection";
    private const string BackwardProperty = "provider.reachedBackward";
    private const string WaitingProperty = "provider.waiting";

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (context.ActivityInput.TryGetValue(BackwardInput, out var backward) && backward is true)
            context.SetProperty(BackwardProperty, true);
        return AdvanceAsync(context);
    }

    private protected abstract ValueTask AdvanceAsync(ActivityExecutionContext context);

    private protected static string TenantOf(ActivityExecutionContext context) =>
        context.GetRequiredService<ITenantAccessor>().TenantId is { Length: > 0 } tenant
            ? tenant
            : throw new InvalidOperationException("A provider's step runs for a tenant only.");

    /// <summary>
    /// The run's binding, which the engine wrote when a confirmed notice started the run. A run without one, a run of
    /// another definition, or another module's step, is a mistake in the workflow.
    /// </summary>
    private protected async Task<RecordRunRow> RunAsync(ActivityExecutionContext context, string module)
    {
        var run = await context.GetRequiredService<IProviderBoard>().FindRunAsync(TenantOf(context),
            context.WorkflowExecutionContext.Id, context.CancellationToken)
            ?? throw new InvalidOperationException(
                $"'{Type}' runs only in a run that a provider's record started.");
        if (run.DefinitionId != context.WorkflowExecutionContext.Workflow.Identity.DefinitionId)
            throw new InvalidOperationException($"'{Type}' does not run in a workflow called by the record's workflow.");
        if (run.Module != module)
            throw new InvalidOperationException(
                $"'{Type}' acts on records of module '{module}'; this run's record is {run.Record}.");
        return run;
    }

    /// <summary>The provider as it may be used now, or why not.</summary>
    private protected static async Task<ProviderResolution> ProviderAsync(ActivityExecutionContext context, RecordRunRow run)
    {
        var directory = context.GetRequiredService<ProviderDirectory>();
        await directory.RefreshAsync(context.CancellationToken);
        return directory.Resolve(run.Domain, run.Module);
    }

    /// <summary>
    /// Waits, saying why, and tries again later. The journal gets a line when the reason changes, not at every try.
    /// </summary>
    private protected void Wait(ActivityExecutionContext context, string reason, TimeSpan after, bool expected = false)
    {
        if (context.GetProperty<string>(WaitingProperty) != reason)
        {
            context.SetProperty(WaitingProperty, reason);
            context.AddExecutionLogEntry("Waiting", reason);
            context.JournalData["Waiting"] = reason;
            context.GetRequiredService<ILoggerFactory>().CreateLogger(GetType()).Log(
                expected ? LogLevel.Information : LogLevel.Warning,
                "Workflow instance {InstanceId} waits at {Activity}: {Reason}",
                context.WorkflowExecutionContext.Id, Type, reason);
        }

        foreach (var timer in context.Bookmarks.Where(b => b.Name == SchedulingStimulusNames.Delay).ToArray())
            context.WorkflowExecutionContext.Bookmarks.Remove(timer);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = SchedulingStimulusNames.Delay,
            Stimulus = new DelayPayload(context.GetRequiredService<TimeProvider>().GetUtcNow() + after),
            Callback = RetryAsync,
            AutoComplete = false
        });
    }

    private protected ValueTask RetryAsync(ActivityExecutionContext context) => AdvanceAsync(context);

    private protected static TimeSpan Setting(ActivityExecutionContext context, string name, TimeSpan otherwise) =>
        context.GetRequiredService<IConfiguration>().GetValue(name, otherwise);

    private protected static async ValueTask CompleteAsync(ActivityExecutionContext context, string outcome)
    {
        context.ClearBookmarks();
        // The flowchart counts visits by that mark, but Elsa forgets an activity's input once it has waited.
        if (context.GetProperty<bool>(BackwardProperty)) context.ActivityInput[BackwardInput] = true;
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }
}
