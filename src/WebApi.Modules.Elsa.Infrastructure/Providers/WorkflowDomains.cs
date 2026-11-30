using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management.Entities;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>A definition would break the rules of business domains.</summary>
internal sealed class WorkflowDomainException(string message) : InvalidOperationException(message);

/// <summary>
/// A definition belongs to one business domain. A definition without a label is the newsroom's, as all were before
/// there were others. The domain is stored in the definition (<see cref="Property"/>); every version has the same one.
/// </summary>
internal static class WorkflowDomains
{
    public const string Property = "softsquare.domain";

    /// <summary>Set on a definition the engine imported from a provider's package: the provider's id.</summary>
    public const string ProviderProperty = "softsquare.provider";

    public const string ProviderChecksumProperty = "softsquare.provider.sha256";

    public static string? LabelOf(WorkflowDefinition definition) =>
        definition.CustomProperties.TryGetValue(Property, out var value) && value?.ToString() is { Length: > 0 } label
            ? label.ToLowerInvariant()
            : null;

    public static string DomainOf(WorkflowDefinition definition) => LabelOf(definition) ?? WorkflowDomain.Newsroom;

    public static string? ProviderOf(WorkflowDefinition definition) =>
        definition.CustomProperties.TryGetValue(ProviderProperty, out var value) && value?.ToString() is { Length: > 0 } id
            ? id
            : null;

    /// <summary>
    /// Whether a step stays inside its own run and belongs to no domain: control flow, timers, variables, and the
    /// question to a person. Every newsroom step, events other runs hear, and starting other workflows are not.
    /// </summary>
    public static bool IsNeutral(string type) =>
        type == "Platform.AskUser" ||
        (ElsaPressDefinitions.IsPressActivity(type) && type != "Elsa.Event" &&
         !type.StartsWith("SoftSquare.Newsroom.", StringComparison.Ordinal));

    /// <summary>
    /// Every type name anywhere in the stored activities, also in places no visitor looks; null when they cannot be
    /// read.
    /// </summary>
    public static IReadOnlyList<string>? TypesIn(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return [];
        try
        {
            using var document = JsonDocument.Parse(root);
            var types = new List<string>();
            ElsaPressDefinitions.Collect(document.RootElement, types);
            CollectMissing(document.RootElement, types);
            return types.Distinct(StringComparer.Ordinal).ToList();
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// A step Elsa could not read is stored as a placeholder that names it and keeps its text, and may come back as that
    /// step once the type is known: so what a placeholder holds counts as part of the workflow.
    /// </summary>
    private static void CollectMissing(JsonElement element, List<string> types)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) CollectMissing(item, types);
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { Length: > 0 } text)
            {
                if (property.Name.Equals("missingTypeName", StringComparison.OrdinalIgnoreCase)) types.Add(text);
                if (property.Name.Equals("originalActivityJson", StringComparison.OrdinalIgnoreCase))
                {
                    using var original = JsonDocument.Parse(text);
                    ElsaPressDefinitions.Collect(original.RootElement, types);
                    CollectMissing(original.RootElement, types);
                }
            }
            else CollectMissing(property.Value, types);
        }
    }

    /// <summary>A provider step's domain, from its activity descriptor; null for any other activity, or none.</summary>
    public static string? DomainOf(global::Elsa.Workflows.Models.ActivityDescriptor? descriptor) =>
        descriptor is not null && descriptor.CustomProperties.TryGetValue(ProviderTypes.DomainProperty, out var domain)
            ? domain?.ToString()
            : null;

    /// <summary>The domain of each provider step among the types; throws on one the engine does not know.</summary>
    public static IReadOnlyList<string> DomainsUsed(IEnumerable<string> types, IActivityRegistry registry) =>
        types.Where(t => t.StartsWith(ProviderTypes.Prefix, StringComparison.Ordinal))
            .Select(t => DomainOf(registry.Find(t))
                ?? throw new WorkflowDomainException($"'{t}' is not a step of a provider this installation knows."))
            .Distinct(StringComparer.Ordinal)
            .ToList();
}
