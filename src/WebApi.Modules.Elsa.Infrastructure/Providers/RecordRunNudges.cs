using System.Collections.Concurrent;
using System.Globalization;
using Elsa.Common.Multitenancy;
using Elsa.Mediator.Contracts;
using Elsa.Workflows.Management.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// Tells the post a run works on that the run moved: each time the engine saves the run (a step ran, it waits, it ended),
/// a message of type <see cref="RunChanged"/> goes to Content's live topic of the post, <c>content:post:{id}</c>. The post's
/// studio then reads the run's timeline and its rights again at once instead of polling them.
/// <para>Content's topic decides who hears it (whoever may see the post), and the message carries no data: the studio reads
/// the timeline through <c>GET /api/elsa/runs/{id}/timeline</c>, which applies who may see what. Only runs that a
/// provider's notice started for a Content post (<see cref="RecordRunRow"/>) send anything; a failure is logged and never
/// fails the save.</para>
/// </summary>
internal sealed class NudgeRecordOfSavedRuns(IProviderBoard board, RecordTopics topics, IServiceProvider services,
    ILogger<NudgeRecordOfSavedRuns> logger, ITenantAccessor? tenant = null) : INotificationHandler<WorkflowInstanceSaved>
{
    /// <summary>The type of the message (no payload).</summary>
    public const string RunChanged = "elsa.run.changed";

    public async Task HandleAsync(WorkflowInstanceSaved notification, CancellationToken cancellationToken)
    {
        var instance = notification.WorkflowInstance;
        var of = instance.TenantId is { Length: > 0 } stored ? stored : tenant?.TenantId;
        if (of is not { Length: > 0 }) return;
        try
        {
            await NudgeAsync(of, instance.Id, topics, ct => board.FindRunAsync(of, instance.Id, ct),
                services.GetService<ILiveMessenger>(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "No live message for the save of workflow instance {InstanceId}.", instance.Id);
        }
    }

    /// <summary>Sends <see cref="RunChanged"/> to the topic of the run's record, when it has one and the host can send.</summary>
    internal static async Task NudgeAsync(string tenantId, string instanceId, RecordTopics topics,
        Func<CancellationToken, Task<RecordRunRow?>> find, ILiveMessenger? messenger, CancellationToken ct)
    {
        if (messenger is null) return;
        var topic = await topics.OfAsync(tenantId, instanceId,
            async token => await find(token) is { } run ? RecordTopics.TopicOf(run) : null, ct);
        if (topic is not null) await messenger.ToTopicAsync(tenantId, topic, RunChanged, null, ct);
    }
}

/// <summary>
/// The live topic of the record each run works on, remembered per run: the record of a run is written once, before the
/// run starts, and never changes, so it is read once (a run with none is remembered as none). At most
/// <see cref="Capacity"/> runs are remembered; past that the memory starts again.
/// </summary>
internal sealed class RecordTopics
{
    public const int Capacity = 4096;

    private readonly ConcurrentDictionary<(string Tenant, string Instance), string?> _known = new();

    /// <summary>Content's post topic for a run of a Content post (<c>content:post:{id}</c>); null for any other record.</summary>
    public static string? TopicOf(RecordRunRow run) =>
        run.Module == "content" && run.RecordType == "post"
        && int.TryParse(run.RecordId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? $"content:post:{id.ToString(CultureInfo.InvariantCulture)}"
            : null;

    public async Task<string?> OfAsync(string tenantId, string instanceId, Func<CancellationToken, Task<string?>> read,
        CancellationToken ct)
    {
        if (_known.TryGetValue((tenantId, instanceId), out var topic)) return topic;
        topic = await read(ct);
        if (_known.Count >= Capacity) _known.Clear();
        _known[(tenantId, instanceId)] = topic;
        return topic;
    }

    internal int Count => _known.Count;
}
