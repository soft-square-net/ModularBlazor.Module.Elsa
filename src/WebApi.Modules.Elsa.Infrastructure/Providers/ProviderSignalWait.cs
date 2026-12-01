using System.ComponentModel;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>A signal wait's bookmark payload.</summary>
public sealed record ProviderSignalStimulus(string Module, string Event, int Version)
{
    public const string BookmarkName = "SoftSquare.Providers.Signal";
}

/// <summary>
/// Waits for a signal about the run's record. The designer shows it once for each signal a listed provider declares.
/// <para>
/// It goes on only from a signal the owning module confirmed for this run, as the engine stored it: resuming its
/// bookmark through Elsa's API makes it look again and nothing else. A signal that came before the run got here is kept.
/// </para>
/// </summary>
[Browsable(false)]
[Activity("SoftSquare.Providers", ProviderTypes.Category, "Waits for something to happen to the run's record.",
    DisplayName = "Provider signal")]
public sealed class ProviderSignalWait : ProviderActivity
{
    public const string Done = "Done";

    [Output(DisplayName = "Payload", Description = "What the module said with the signal, as JSON.")]
    public Output<string?>? Payload { get; set; }

    private protected override async ValueTask AdvanceAsync(ActivityExecutionContext context)
    {
        var (module, key) = ProviderTypes.Parse(Type, ProviderTypes.SignalPrefix)
            ?? throw new InvalidOperationException($"'{Type}' is not a provider's signal: use one from the list.");
        var run = await RunAsync(context, module);
        var tenant = TenantOf(context);
        var version = Version;
        var signal = await context.GetRequiredService<IProviderBoard>().InStoreAsync(tenant,
            (store, token) => store.TakeSignalAsync(run.InstanceId, module, key, version, context.Id, token),
            context.CancellationToken);
        if (signal is not null)
        {
            Payload?.Set(context, signal.Payload);
            context.AddExecutionLogEntry("Signalled", $"Module '{module}' confirmed '{key}' of {run.Record}.");
            await CompleteAsync(context, Done);
            return;
        }

        if (context.Bookmarks.All(b => b.Name != ProviderSignalStimulus.BookmarkName))
            context.CreateBookmark(new CreateBookmarkArgs
            {
                BookmarkName = ProviderSignalStimulus.BookmarkName,
                Stimulus = new ProviderSignalStimulus(module, key, version),
                Callback = RetryAsync,
                IncludeActivityInstanceId = false, // so that a signal finds it by what it waits for
                AutoBurn = false,
                AutoComplete = false
            });

        // The signal cannot come while the provider cannot be asked about it: say so.
        var resolution = await ProviderAsync(context, run);
        var problem = resolution.Problem
            ?? (resolution.Provider!.Provider.Workflows.Event(key, version) is null
                ? $"Module '{module}' no longer declares signal '{key}' version {version}."
                : null);
        await WaitAsync(context, problem ?? $"Waiting for '{key}' from module '{module}'.",
            Setting(context, RecheckSetting, TimeSpan.FromMinutes(5)),
            problem is null ? null : ProblemReasons.ModuleUnavailable);
    }
}
