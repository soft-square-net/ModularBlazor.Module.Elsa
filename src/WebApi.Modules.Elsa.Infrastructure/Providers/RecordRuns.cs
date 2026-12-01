using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Helpers;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Medallion.Threading;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// Acts on providers' notices. <b>A notice proves nothing</b>: anyone who can publish an integration event can write
/// one. So the engine takes from it only which module to ask and about what, asks that module's declared confirm route
/// as the domain's identity in the notice's tenant, and uses only the answer.
/// <para>
/// Nothing is sent for a module no administrator listed, or for a listed one whose domain has no identity. A notice that
/// the module does not confirm is dropped and logged; a failure that may pass is thrown, so the host delivers the notice
/// again.
/// </para>
/// </summary>
internal sealed partial class RecordRuns(
    ProviderDirectory directory, ProviderHttp http, IProviderBoard board, ITenantAccessor tenant,
    IWorkflowDefinitionService definitions, IWorkflowDefinitionStore definitionStore, IWorkflowInstanceStore instances,
    IWorkflowRuntime runtime, IWorkflowResumer resumer, IStimulusHasher hasher, ElsaPressDefinitions checks,
    IDistributedLockProvider locks, IProblemBoard problems, ILogger<RecordRuns> logger)
{
    public const string RunPrefix = "wr";

    public async Task HandleAsync(IntegrationEnvelope envelope, CancellationToken ct)
    {
        if (Read(envelope.Data) is not { } notice || !RunRecordRef.TryParse(notice.Record, out var record) ||
            !RunRecordRef.IsSafeId(notice.Occurrence) || string.IsNullOrWhiteSpace(notice.Area) ||
            notice.Area.Length > RunRecordRef.MaxIdLength)
        {
            Drop(envelope, "it is not a workflow notice");
            return;
        }

        // The module is the one the event type names; the record has to be its own. The envelope's source says nothing.
        var module = record.Module;
        if (!string.Equals(envelope.Type, WorkflowSignal.TypeOf(module), StringComparison.Ordinal))
        {
            Drop(envelope, $"a notice of type '{envelope.Type}' may not name a record of module '{module}'");
            return;
        }

        // Before anything is sent or even read from the catalog.
        if (!directory.Settings.IsListedAnywhere(module))
        {
            Drop(envelope, $"no administrator listed module '{module}' for a domain");
            return;
        }

        // From here on a failure is delivered again. One that keeps a workflow from starting is a problem when it lasts.
        try
        {
            await ProcessAsync(envelope, module, record, notice, ct);
        }
        catch (StartFailedException exception)
        {
            await NoteStartAsync(module, record, notice, exception.Reason, exception.Definition, ct);
            exception.Cause.Throw();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Not known to be a start: only a record that has no run yet can be waiting for one.
            if ((await RunsOfAsync(record, ct)).Count == 0)
                await NoteStartAsync(module, record, notice, ProblemReasons.StartModule, null, ct);
            throw;
        }

        await NoteAsync(record, (store, token) =>
            store.CloseAsync(ProblemStore.StartKey(record.ToString(), notice.Occurrence), token), ct);
    }

    private async Task ProcessAsync(IntegrationEnvelope envelope, string module, RunRecordRef record,
        WorkflowSignal notice, CancellationToken ct)
    {
        await directory.RefreshAsync(ct);
        if (Resolve(module) is not { } found)
        {
            // It may just have been installed or activated.
            await directory.RefreshAsync(TimeSpan.FromSeconds(2), ct);
            if (Resolve(module) is { } afterwards) found = afterwards;
            else if (directory.Catalog is null)
                throw new PlatformUnavailableException("The workflow provider catalog has not been read.");
            else
            {
                Drop(envelope, Problem(module));
                return;
            }
        }

        if (found.Provider is not { } provider)
        {
            // Listed and active, with no identity: an operator can set one, so the notice is kept for later.
            logger.LogError("Notice {EventId} for module {Module} waits: {Problem}", envelope.Id, module, found.Problem);
            throw new PlatformUnavailableException(found.Problem!);
        }

        if (provider.Provider.Workflows.Event(notice.Event, notice.Version) is not { } declared)
        {
            Drop(envelope, $"module '{module}' declares no event '{notice.Event}' version {notice.Version}");
            return;
        }

        if (declared.RecordType != record.Type ||
            ProviderDirectory.Route(module, declared.ConfirmPath, record.Id) is not { } route)
        {
            Drop(envelope, $"event '{declared.Key}' is not about records of type '{record.Type}'");
            return;
        }

        if (declared.Kind == WorkflowEventKinds.Start)
            await StartNotedAsync(envelope, provider, declared, route, record, notice, ct);
        else if (declared.Kind == WorkflowEventKinds.Signal)
            await SignalAsync(envelope, provider, declared, route, record, notice, ct);
        else
            Drop(envelope, $"event '{declared.Key}' is neither a start nor a signal");
    }

    /// <summary>A start that failed, and why as far as it got.</summary>
    private sealed class StartFailedException(Exception cause, string reason, string? definition) : Exception
    {
        public ExceptionDispatchInfo Cause { get; } = ExceptionDispatchInfo.Capture(cause);
        public string Reason { get; } = reason;
        public string? Definition { get; } = definition;
    }

    /// <summary>How far a start got, for the reason of its failure.</summary>
    private sealed class StartProgress
    {
        public string Reason { get; set; } = ProblemReasons.StartModule;
        public string? Definition { get; set; }
    }

    private async Task StartNotedAsync(IntegrationEnvelope envelope, UsableProvider provider,
        WorkflowEventDefinition declared, string route, RunRecordRef record, WorkflowSignal notice, CancellationToken ct)
    {
        var progress = new StartProgress();
        try
        {
            await StartAsync(envelope, provider, declared, route, record, notice, progress, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new StartFailedException(exception, progress.Reason, progress.Definition);
        }
    }

    private Task<IReadOnlyList<RecordRunRow>> RunsOfAsync(RunRecordRef record, CancellationToken ct) =>
        board.InStoreAsync(tenant.TenantId!,
            (store, token) => store.RunsOfRecordAsync(record.Module, record.Type, record.Id, token), ct);

    private Task NoteStartAsync(string module, RunRecordRef record, WorkflowSignal notice, string reason,
        string? definition, CancellationToken ct) =>
        NoteAsync(record, (store, token) => store.ObserveAsync(
            new ProblemSeen(ProblemStore.StartKey(record.ToString(), notice.Occurrence), ProblemKinds.Start, reason,
                module, record.ToString()) { DefinitionId = definition, Occurrence = notice.Occurrence },
            atOnce: false, token), ct);

    /// <summary>Never changes what becomes of the notice.</summary>
    private async Task NoteAsync(RunRecordRef record, Func<ProblemStore, CancellationToken, Task> note,
        CancellationToken ct)
    {
        try
        {
            await problems.InStoreAsync(tenant.TenantId!, note, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "A start problem of {Record} could not be noted.", record.ToString());
        }
    }

    /// <summary>The module in the domain it is listed and active for; null when it is in none.</summary>
    private ProviderResolution? Resolve(string module) =>
        directory.Listed().FirstOrDefault(p => p.Provider.Module == module) is { Provider: not null } listed
            ? directory.Resolve(listed.Domain, module)
            : null;

    private string Problem(string module) =>
        $"module '{module}' is listed but is not an active workflow provider of the domain it is listed for";

    private async Task StartAsync(IntegrationEnvelope envelope, UsableProvider provider, WorkflowEventDefinition declared,
        string route, RunRecordRef record, WorkflowSignal notice, StartProgress progress, CancellationToken ct)
    {
        var offered = RunPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var answer = await ConfirmAsync(envelope, provider, route,
            new WorkflowEventConfirmRequest(notice.Occurrence, offered, record.ToString(), notice.Area), ct);
        if (answer is null) return;

        // An id of this engine's own shape: a module cannot name a newsroom run, or any other, as the one to start.
        if (answer.RunId is null || !RunId().IsMatch(answer.RunId) || answer.Record != record.ToString() ||
            !IsArea(answer.Area) || !RunRecordRef.IsSafeId(answer.Definition))
        {
            Drop(envelope, $"module '{provider.Module}' confirmed it with an answer that does not fit");
            return;
        }

        if (!TryPayload(declared, answer.Payload, out var payload, out var why))
        {
            Drop(envelope, why);
            return;
        }

        var runId = answer.RunId;
        await using var held = await locks.AcquireLockAsync($"elsa-record-run:{tenant.TenantId}:{runId}",
            TimeSpan.FromSeconds(60), ct);
        if (await instances.FindAsync(new WorkflowInstanceFilter { Id = runId }, ct) is not null) return;

        var bound = await board.FindRunAsync(tenant.TenantId!, runId, ct);
        if (bound is not null && bound.Record != record.ToString())
        {
            Drop(envelope, $"run {runId} is bound to another record");
            return;
        }

        var definitionId = bound?.DefinitionId ?? answer.Definition!;
        progress.Definition = definitionId;
        progress.Reason = ProblemReasons.StartNoWorkflow;
        var published = await definitionStore.FindAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = definitionId,
            VersionOptions = bound is null ? VersionOptions.Published : VersionOptions.SpecificVersion(bound.DefinitionVersion)
        }, ct) ?? throw new PlatformUnavailableException(
            $"Module '{provider.Module}' wants workflow '{definitionId}', which this tenant has no published version of.");
        progress.Reason = ProblemReasons.StartFailed;
        if (WorkflowDomains.DomainOf(published) != provider.Domain)
        {
            Drop(envelope, $"workflow '{definitionId}' is not of domain '{provider.Domain}'");
            return;
        }

        if (await RefusedAsync(published.StringData, provider, record, ct) is { } refused)
        {
            Drop(envelope, $"workflow '{definitionId}' may not run for {record}: {refused}");
            return;
        }

        var row = await board.InStoreAsync(tenant.TenantId!, (store, token) => store.AddRunAsync(new RecordRunRow
        {
            InstanceId = runId, TenantId = tenant.TenantId!, Domain = provider.Domain, Module = record.Module,
            RecordType = record.Type, RecordId = record.Id, Area = answer.Area, DefinitionId = definitionId,
            DefinitionVersion = published.Version, EventKey = declared.Key, Occurrence = notice.Occurrence,
            RecordVersion = VersionIn(payload), CreatedAt = DateTimeOffset.UtcNow
        }, token), ct);

        var handle = WorkflowDefinitionHandle.ByDefinitionId(definitionId, VersionOptions.SpecificVersion(row.DefinitionVersion));
        if (await definitions.FindWorkflowGraphAsync(handle, ct) is null)
            throw new PlatformUnavailableException($"Workflow '{definitionId}' version {row.DefinitionVersion} cannot be loaded.");

        var input = Values(payload);
        var client = await runtime.CreateClientAsync(runId, ct);
        var response = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = handle,
            CorrelationId = record.ToString(),
            Input = input,
            Properties = input.ToDictionary(p => p.Key, p => p.Value)
        }, ct);
        if (response.CannotStart)
            throw new InvalidOperationException($"Workflow '{definitionId}' refused to start for {record}.");
        logger.LogInformation("Started workflow {DefinitionId} as {InstanceId} for {Record}: {Status}.",
            definitionId, runId, record, response.SubStatus);
    }

    private async Task SignalAsync(IntegrationEnvelope envelope, UsableProvider provider, WorkflowEventDefinition declared,
        string route, RunRecordRef record, WorkflowSignal notice, CancellationToken ct)
    {
        var runs = await board.InStoreAsync(tenant.TenantId!,
            (store, token) => store.RunsOfRecordAsync(record.Module, record.Type, record.Id, token), ct);
        foreach (var run in runs.Where(r => r.Domain == provider.Domain))
        {
            var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = run.InstanceId }, ct);
            if (instance is null || instance.Status == WorkflowStatus.Finished) continue;

            var stored = await board.InStoreAsync(tenant.TenantId!,
                (store, token) => store.FindSignalAsync(run.InstanceId, record.Module, notice.Occurrence, token), ct);
            if (stored is null)
            {
                // Confirmed for each run it would wake: the module says whether that run is still the record's.
                var answer = await ConfirmAsync(envelope, provider, route,
                    new WorkflowEventConfirmRequest(notice.Occurrence, run.InstanceId, record.ToString(), notice.Area), ct);
                if (answer is null) continue;
                if (answer.RunId != run.InstanceId || answer.Record != record.ToString() || answer.Area != run.Area)
                {
                    Drop(envelope, $"module '{provider.Module}' confirmed it for run {run.InstanceId} with an answer " +
                                   "that does not fit the run");
                    continue;
                }

                if (!TryPayload(declared, answer.Payload, out var payload, out var why))
                {
                    Drop(envelope, why);
                    continue;
                }

                await board.InStoreAsync(tenant.TenantId!, async (store, token) =>
                {
                    await store.AddSignalAsync(new RunSignalRow
                    {
                        InstanceId = run.InstanceId, Module = record.Module, Occurrence = notice.Occurrence,
                        TenantId = tenant.TenantId!, EventKey = declared.Key, EventVersion = declared.Version,
                        Payload = payload?.GetRawText()
                    }, token);
                    if (VersionIn(payload) is { } version)
                        await store.SetRecordVersionAsync(run.InstanceId, version, token);
                    return true;
                }, ct);
            }
            else if (stored.ConsumedBy is not null || stored.EventKey != declared.Key)
                continue;

            // The row is what wakes the step; this only makes it look now.
            var stimulus = new ProviderSignalStimulus(record.Module, declared.Key, declared.Version);
            await resumer.ResumeAsync(new BookmarkFilter
            {
                Name = ProviderSignalStimulus.BookmarkName,
                Hash = hasher.Hash(ProviderSignalStimulus.BookmarkName, stimulus),
                WorkflowInstanceId = run.InstanceId
            }, cancellationToken: ct);
        }
    }

    /// <summary>The module's yes; null when it says no for good. Anything else is thrown, to be tried again.</summary>
    private async Task<WorkflowEventConfirmation?> ConfirmAsync(IntegrationEnvelope envelope, UsableProvider provider,
        string route, WorkflowEventConfirmRequest request, CancellationToken ct)
    {
        var answer = await http.SendAsync(provider.Identity, tenant.TenantId, HttpMethod.Post, route, request, null, ct);
        if (answer.Status == System.Net.HttpStatusCode.NotFound && answer.Code == WorkflowRefusal.Event)
        {
            Drop(envelope, $"module '{provider.Module}' does not confirm it");
            return null;
        }

        if (!answer.IsSuccess)
            throw new PlatformUnavailableException(
                $"Module '{provider.Module}' answered {answer.Described} to a confirmation.");
        try
        {
            return JsonSerializer.Deserialize<WorkflowEventConfirmation>(answer.Body, PlatformApi.Json)
                ?? throw new PlatformUnavailableException($"Module '{provider.Module}' confirmed with nothing.");
        }
        catch (JsonException exception)
        {
            throw new PlatformUnavailableException($"Module '{provider.Module}' confirmed with an unreadable answer.",
                exception);
        }
    }

    /// <summary>
    /// The checks of saving, repeated for what is about to run: neutral steps and this module's own, for this kind of
    /// record.
    /// </summary>
    private async Task<string?> RefusedAsync(string? root, UsableProvider provider, RunRecordRef record, CancellationToken ct)
    {
        if (await checks.RefusedAsync(root, pressAuthor: false, ct) is { } refused) return refused;
        if (WorkflowDomains.TypesIn(root) is not { } types) return "its activities cannot be read";
        foreach (var type in types)
        {
            if (!type.StartsWith(ProviderTypes.Prefix, StringComparison.Ordinal))
            {
                if (!WorkflowDomains.IsNeutral(type)) return $"it uses '{type}'";
                continue;
            }

            var parsed = ProviderTypes.Parse(type, ProviderTypes.ActionPrefix)
                ?? ProviderTypes.Parse(type, ProviderTypes.SignalPrefix);
            if (parsed?.Module != record.Module) return $"'{type}' is not a step of module '{record.Module}'";
        }

        return null;
    }

    private static bool IsArea(string? area) =>
        !string.IsNullOrWhiteSpace(area) && area.Length <= RunRecordRef.MaxIdLength;

    private static bool TryPayload(WorkflowEventDefinition declared, JsonElement? given, out JsonElement? payload, out string why)
    {
        payload = given is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } value ? value : null;
        why = "";
        if (declared.PayloadSchema is null)
        {
            payload = null; // none declared: nothing is taken
            return true;
        }

        if (!DecisionSchema.TryRead(declared.PayloadSchema, out var fields, out _))
        {
            why = $"the payload schema of '{declared.Key}' cannot be read";
            return false;
        }

        var errors = DecisionSchema.Validate(fields, payload);
        if (errors.Count == 0) return true;
        why = $"its payload does not fit the schema of '{declared.Key}': " +
              string.Join(", ", errors.Select(e => $"{e.Field} {e.Code}"));
        return false;
    }

    /// <summary>
    /// The record's version, where a payload's schema declares a whole number <c>version</c>. The platform's contract has
    /// no member for it.
    /// </summary>
    private static long? VersionIn(JsonElement? payload) =>
        payload is { ValueKind: JsonValueKind.Object } fields && fields.TryGetProperty("version", out var version) &&
        version.ValueKind == JsonValueKind.Number && version.TryGetInt64(out var number)
            ? number
            : null;

    private static Dictionary<string, object> Values(JsonElement? payload)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in DecisionSchema.Answered(payload))
            values[key] = value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => value.TryGetInt64(out var whole) ? whole : value.GetDecimal(),
                _ => value.GetString()!
            };
        return values;
    }

    private static WorkflowSignal? Read(JsonElement data)
    {
        try
        {
            return data.ValueKind == JsonValueKind.Object &&
                   data.Deserialize<WorkflowSignal>(PlatformApi.Json) is { Event: not null, Record: not null,
                       Area: not null, Occurrence: not null } notice
                ? notice
                : null;
        }
        catch (JsonException) { return null; }
    }

    private void Drop(IntegrationEnvelope envelope, string why) =>
        logger.LogWarning("Workflow notice {EventId} of tenant {Tenant} was dropped: {Reason}.", envelope.Id,
            envelope.TenantId, why);

    [GeneratedRegex("^wr[0-9a-f]{32}$")]
    private static partial Regex RunId();
}

/// <summary>Takes every module's notices, in the notice's tenant.</summary>
internal sealed class WorkflowSignalHandler(IElsaRunner engine) : IIntegrationEventHandler
{
    public Task HandleAsync(IntegrationEnvelope envelope, CancellationToken ct) =>
        engine.RunInTenantAsync(envelope.TenantId, async (services, token) =>
        {
            await ((RecordRuns)services.GetService(typeof(RecordRuns))!).HandleAsync(envelope, token);
            return true;
        }, ct);
}
