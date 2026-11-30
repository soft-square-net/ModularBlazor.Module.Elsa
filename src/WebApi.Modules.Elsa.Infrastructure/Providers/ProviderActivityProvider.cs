using System.Text.Json;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.UIHints;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using Port = Elsa.Workflows.Models.Port;
using PortType = Elsa.Workflows.Models.PortType;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>An action or a signal of a provider, as an activity is made from it.</summary>
internal sealed record Declared(string Domain, string Module, WorkflowActionDefinition? Action, WorkflowEventDefinition? Signal)
{
    public const string ActionKind = "action";
    public const string SignalKind = "signal";

    public string Kind => Action is not null ? ActionKind : SignalKind;
    public string Key => Action?.Key ?? Signal!.Key;
    public int Version => Action?.Version ?? Signal!.Version;

    public string TypeName => Action is not null ? ProviderTypes.Action(Module, Key) : ProviderTypes.Signal(Module, Key);

    public static IEnumerable<Declared> Of(string domain, WorkflowProvider provider) =>
        provider.Workflows.Actions.Select(a => new Declared(domain, provider.Module, a, null))
            .Concat(provider.Workflows.Events.Where(e => e.Kind == WorkflowEventKinds.Signal)
                .Select(e => new Declared(domain, provider.Module, null, e)));

    public ProviderDeclarationRow ToRow(string tenantId) => new()
    {
        TenantId = tenantId, Module = Module, Kind = Kind, Key = Key, Version = Version, Domain = Domain,
        Declaration = Action is not null
            ? JsonSerializer.Serialize(Action, PlatformApi.Json)
            : JsonSerializer.Serialize(Signal, PlatformApi.Json)
    };

    public static Declared? From(ProviderDeclarationRow row) => row.Kind switch
    {
        ActionKind when JsonSerializer.Deserialize<WorkflowActionDefinition>(row.Declaration, PlatformApi.Json) is { } action =>
            new(row.Domain, row.Module, action, null),
        SignalKind when JsonSerializer.Deserialize<WorkflowEventDefinition>(row.Declaration, PlatformApi.Json) is { } signal =>
            new(row.Domain, row.Module, null, signal),
        _ => null
    };
}

/// <summary>
/// The current tenant's activities made from providers' declarations: one for each declared action, calling that action
/// only, and one for each declared signal. Elsa asks again whenever its registry is refreshed, which the engine does
/// when the catalog changes and the designer does when it loads, so nothing needs a restart.
/// <para>
/// A listed, active provider's activities are offered. Those of a provider that was removed or unlisted stay known, so
/// that workflows still load and their runs can wait, but are not offered.
/// </para>
/// </summary>
internal sealed class ProviderActivityProvider(
    IActivityDescriber describer, ProviderDirectory directory, IProviderBoard board, ITenantAccessor tenant,
    ILogger<ProviderActivityProvider> logger) : IActivityProvider
{
    public async ValueTask<IEnumerable<ActivityDescriptor>> GetDescriptorsAsync(CancellationToken cancellationToken = default)
    {
        if (tenant.TenantId is not { Length: > 0 } tenantId) return [];
        await directory.RefreshAsync(cancellationToken);

        var live = directory.Listed().SelectMany(p => Declared.Of(p.Domain, p.Provider)).ToList();
        var all = live.ToDictionary(d => (d.TypeName, d.Version), d => (Declaration: d, Offered: true));
        foreach (var known in await KnownAsync(tenantId, cancellationToken))
            all.TryAdd((known.TypeName, known.Version), (known, false));

        var descriptors = new List<ActivityDescriptor>();
        foreach (var (declared, offered) in all.Values.OrderBy(v => v.Declaration.TypeName, StringComparer.Ordinal)
                     .ThenBy(v => v.Declaration.Version))
            descriptors.Add(await DescribeAsync(declared, offered, tenantId, cancellationToken));
        return descriptors;
    }

    private async Task<IEnumerable<Declared>> KnownAsync(string tenantId, CancellationToken ct)
    {
        try
        {
            var rows = await board.InStoreAsync(tenantId, (store, token) => store.DeclarationsAsync(token), ct);
            return rows.Select(Declared.From).OfType<Declared>().ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Asked before the tenant's tables are there; the next refresh has them.
            logger.LogWarning(exception, "The stored provider declarations of tenant {Tenant} could not be read.", tenantId);
            return [];
        }
    }

    private async Task<ActivityDescriptor> DescribeAsync(Declared declared, bool offered, string tenantId, CancellationToken ct)
    {
        var type = declared.TypeName;
        var isAction = declared.Action is not null;
        var descriptor = await describer.DescribeActivityAsync(
            isAction ? typeof(ProviderAction) : typeof(ProviderSignalWait), ct);
        var titles = declared.Action?.Titles ?? declared.Signal!.Titles;
        var title = titles.TryGetValue("en", out var en) ? en : declared.Key;

        descriptor.TypeName = type;
        descriptor.Name = type[(type.LastIndexOf('.') + 1)..];
        descriptor.Version = declared.Version;
        descriptor.TenantId = tenantId;
        descriptor.DisplayName = isAction ? $"{title} ({declared.Module})" : $"Wait: {title} ({declared.Module})";
        descriptor.Description = isAction
            ? $"Asks module '{declared.Module}' to carry out '{declared.Key}' v{declared.Version} on the run's record."
            : $"Waits for '{declared.Key}' v{declared.Version} of the run's record in module '{declared.Module}'.";
        descriptor.Category = $"{ProviderTypes.Category}: {declared.Domain}";
        descriptor.IsBrowsable = offered;
        descriptor.CustomProperties[ProviderTypes.DomainProperty] = declared.Domain;
        descriptor.Constructor = context =>
        {
            var result = isAction
                ? Construct(context.CreateActivity<ProviderAction>())
                : Construct(context.CreateActivity<ProviderSignalWait>());
            return result;

            global::Elsa.Workflows.Models.ActivityConstructionResult Construct<T>(
                global::Elsa.Workflows.Models.ActivityConstructionResult<T> made) where T : IActivity
            {
                made.Activity.Type = type;
                return made;
            }
        };

        if (declared.Action is not { } action)
        {
            descriptor.Ports = [new Port { Name = ProviderSignalWait.Done, DisplayName = "Done", Type = PortType.Flow }];
            return descriptor;
        }

        descriptor.Ports = action.Outcomes.Select(outcome => new Port
        {
            Name = outcome.Key,
            DisplayName = outcome.Titles.TryGetValue("en", out var name) ? name : outcome.Key,
            Type = PortType.Flow
        }).ToList();

        if (action.DecisionPermission is null)
            foreach (var decision in descriptor.Inputs.Where(i =>
                         i.Name is ProviderAction.DecisionStepName or ProviderAction.DecisionChoiceName).ToList())
                descriptor.Inputs.Remove(decision);
        if (action.InputSchema is not null && DecisionSchema.TryRead(action.InputSchema, out var fields, out _))
            for (var i = 0; i < fields.Count; i++)
                descriptor.Inputs.Add(FieldInput(fields[i], i));
        return descriptor;
    }

    private static InputDescriptor FieldInput(DecisionField field, int order)
    {
        var name = ProviderTypes.InputName(field.Key);
        var description = field.Descriptions.TryGetValue("en", out var text) ? text : "";
        if (field.Required) description = $"Required. {description}".Trim();
        if (field.Kind == DecisionFieldKind.Choice) description = $"{description} One of: {string.Join(", ", field.Options)}.".Trim();
        if (field.Kind == DecisionFieldKind.Date) description = $"{description} A date such as 2026-11-30.".Trim();

        return new InputDescriptor
        {
            Name = name,
            DisplayName = field.Titles.TryGetValue("en", out var title) ? title : field.Key,
            Description = description,
            Category = "Input",
            Order = order,
            Type = field.Kind == DecisionFieldKind.Boolean ? typeof(bool?) : typeof(string),
            IsWrapped = true,
            IsSynthetic = true,
            IsBrowsable = true,
            UIHint = field.Kind switch
            {
                DecisionFieldKind.Boolean => InputUIHints.Checkbox,
                DecisionFieldKind.Multiline => InputUIHints.MultiLine,
                _ => InputUIHints.SingleLine
            },
            ValueGetter = activity => activity.SyntheticProperties.TryGetValue(name, out var value) ? value : null,
            ValueSetter = (activity, value) => activity.SyntheticProperties[name] = value!
        };
    }
}
