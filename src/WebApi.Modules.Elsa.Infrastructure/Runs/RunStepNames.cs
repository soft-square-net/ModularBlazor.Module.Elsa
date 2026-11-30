using System.Runtime.CompilerServices;
using System.Text.Json;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>
/// Which step names a run's timeline shows. A name is read by everyone who may see the run's record, so only one a
/// workflow's author chose goes out. Internal are:
/// <list type="bullet">
/// <item>a name a shipped workflow gives that kind of step (<c>file</c>, <c>handIn</c>, ...), also in a copy of it;</item>
/// <item>the name Studio makes up for a new step: the kind's own name with a number (<c>AskToReview1</c>).</item>
/// </list>
/// </summary>
internal sealed class RunStepNames
{
    private static readonly ConditionalWeakTable<ShippedWorkflowCatalog, RunStepNames> Cache = new();

    private readonly HashSet<(string Type, string Name)> _shipped = [];

    private RunStepNames(ShippedWorkflowCatalog catalog)
    {
        foreach (var workflow in catalog.All)
        {
            using var root = JsonDocument.Parse(workflow.Root);
            Collect(root.RootElement);
        }
    }

    public static RunStepNames Of(ShippedWorkflowCatalog catalog) => Cache.GetValue(catalog, c => new RunStepNames(c));

    /// <summary>The name to show for a step of this activity type, or null when it has none an author chose.</summary>
    public string? Shown(string type, string? name) =>
        string.IsNullOrWhiteSpace(name) || _shipped.Contains((type, name)) || IsGenerated(type, name) ? null : name;

    private static bool IsGenerated(string type, string name)
    {
        var kind = type[(type.LastIndexOf('.') + 1)..];
        return name.StartsWith(kind, StringComparison.OrdinalIgnoreCase) &&
               name.AsSpan(kind.Length).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private void Collect(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) Collect(item);
        if (element.ValueKind != JsonValueKind.Object) return;
        if (element.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
            _shipped.Add((type.GetString()!, name.GetString()!));
        foreach (var property in element.EnumerateObject()) Collect(property.Value);
    }
}
