using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// What a run that a provider's notice started works on (table <c>workflow_record_runs</c>), as the owning module
/// confirmed it. It is the only place such a run's domain, record and area come from. Written once, before the run
/// starts; nothing a workflow's author or Elsa's API can change reaches it. Only <see cref="RecordVersion"/> moves, as
/// the module says how far the record got.
/// </summary>
public sealed class RecordRunRow : ITenantOwned
{
    public string InstanceId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Module { get; set; } = "";
    public string RecordType { get; set; } = "";
    public string RecordId { get; set; } = "";

    /// <summary>The record's area, as the module's confirmation said.</summary>
    public string Area { get; set; } = "";

    public string DefinitionId { get; set; } = "";

    /// <summary>The version that was published when the run started: the one it runs.</summary>
    public int DefinitionVersion { get; set; }

    /// <summary>The start event and its occurrence.</summary>
    public string EventKey { get; set; } = "";
    public string Occurrence { get; set; } = "";

    /// <summary>The record's version as the module last said it; null while it said none.</summary>
    public long? RecordVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// When the problem sweep found the run over (or gone), after which it is not looked at again. Empty while it runs.
    /// </summary>
    public DateTimeOffset? OverAt { get; set; }

    public string Record => $"{Module}:{RecordType}:{RecordId}";
}

/// <summary>
/// A signal the owning module confirmed for one run (table <c>workflow_signals</c>). A waiting step goes on only from a
/// row here that nothing has taken yet, so resuming its bookmark through Elsa's API does nothing, and a signal that
/// comes before the step waits is still there when it does. One row for each (run, module, occurrence).
/// </summary>
public sealed class RunSignalRow : ITenantOwned
{
    public string InstanceId { get; set; } = "";
    public string Module { get; set; } = "";
    public string Occurrence { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string EventKey { get; set; } = "";
    public int EventVersion { get; set; }

    /// <summary>The payload as confirmed and checked against the declared schema.</summary>
    public string? Payload { get; set; }

    public DateTimeOffset ReceivedAt { get; set; }

    /// <summary>The activity instance that took it. The concurrency token: one step takes it.</summary>
    public string? ConsumedBy { get; set; }

    public DateTimeOffset? ConsumedAt { get; set; }
}

/// <summary>
/// A command to a provider (table <c>workflow_commands</c>), stored before it is first sent: every repeat sends the
/// same bytes under the same command id.
/// </summary>
public sealed class RunCommandRow : ITenantOwned
{
    public string CommandId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string Module { get; set; } = "";
    public string ActionKey { get; set; } = "";
    public int ActionVersion { get; set; }

    /// <summary>The <see cref="soft.square.net.WebApi.Contracts.Workflows.WorkflowCommandEnvelope"/> as JSON.</summary>
    public string Envelope { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// An action or event a listed provider declared (table <c>workflow_provider_declarations</c>), kept so that the
/// activities of workflows stay known when the provider is removed or the catalog cannot be read: such a run waits and
/// says why, instead of failing to load. It never makes anything usable: that is asked of the live catalog.
/// </summary>
public sealed class ProviderDeclarationRow : ITenantOwned
{
    public string TenantId { get; set; } = "";
    public string Module { get; set; } = "";

    /// <summary><c>action</c> or <c>signal</c>.</summary>
    public string Kind { get; set; } = "";

    public string Key { get; set; } = "";
    public int Version { get; set; }
    public string Domain { get; set; } = "";

    /// <summary>The declaration as JSON.</summary>
    public string Declaration { get; set; } = "";

    public DateTimeOffset SeenAt { get; set; }
}
