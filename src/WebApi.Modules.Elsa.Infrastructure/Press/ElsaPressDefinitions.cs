using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

/// <summary>Stored labels, and what a definition may contain.</summary>
internal sealed class ElsaPressDefinitions(IWorkflowDefinitionStore store, IActivitySerializer serializer, IActivityVisitor visitor)
{
    /// <summary>
    /// What an author who holds design only for a press may use: steps that stay inside their own run. Not in it, because
    /// they reach past the press: starting other workflows (execute, dispatch, a reusable workflow), publishing events
    /// (they wake any run in the tenant), tasks, the generic Ask user (its author writes the question and picks who is
    /// asked), and the older newsroom activities (their inputs name the post they act on).
    /// </summary>
    private static readonly HashSet<string> PressActivities = new(StringComparer.Ordinal)
    {
        // The newsroom's run activities act on the run's own post and press only (the engine's binding, no inputs), so a
        // press may use them. The older newsroom activities and Ask user are not here.
        "SoftSquare.Newsroom.RunFilePost", "SoftSquare.Newsroom.RunProduceContents",
        "SoftSquare.Newsroom.RunContentTask", "SoftSquare.Newsroom.RunAssignReviewer",
        "SoftSquare.Newsroom.RunPublishWhenDue", "SoftSquare.Newsroom.RunReleaseLocks",
        "SoftSquare.Newsroom.RunNotifyWriter", "SoftSquare.Newsroom.AskToHandIn",
        "SoftSquare.Newsroom.AskToReview", "SoftSquare.Newsroom.AskToHandOver",
        "SoftSquare.Newsroom.AskToPublish", "SoftSquare.Newsroom.AskToTakeDown",
        "Elsa.Workflow", "Elsa.Flowchart", "Elsa.Sequence", "Elsa.StateMachine", "Elsa.Parallel", "Elsa.Fork",
        "Elsa.FlowFork", "Elsa.FlowJoin", "Elsa.FlowNode", "Elsa.FlowDecision", "Elsa.FlowSwitch", "Elsa.If",
        "Elsa.Switch", "Elsa.For", "Elsa.ForEach", "Elsa.ParallelForEach", "Elsa.While", "Elsa.Break",
        "Elsa.Start", "Elsa.End", "Elsa.Finish", "Elsa.Complete", "Elsa.Fault", "Elsa.SetName", "Elsa.SetOutput",
        "Elsa.SetVariable", "Elsa.Correlate", "Elsa.WriteLine", "Elsa.Event", "Elsa.Delay", "Elsa.StartAt",
        "Elsa.Timer", "Elsa.Cron"
    };

    public async Task<IReadOnlyList<WorkflowDefinition>> VersionsAsync(string definitionId, CancellationToken ct) =>
        (await store.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId }, ct)).ToList();

    public Task<WorkflowDefinition?> VersionRowAsync(string id, CancellationToken ct) =>
        store.FindAsync(new WorkflowDefinitionFilter { Id = id }, ct);

    public static string LabelOf(WorkflowDefinition version) =>
        version.CustomProperties.TryGetValue(PressLabel.Property, out var value) &&
        value?.ToString() is { Length: > 0 } label ? label : PressLabel.System;

    /// <summary>The definition's label; null when it does not exist or its versions disagree.</summary>
    public static string? LabelOf(IReadOnlyList<WorkflowDefinition> versions) =>
        versions.Select(LabelOf).Distinct(StringComparer.Ordinal).ToList() is [var label] ? label : null;

    /// <summary>Why the activities may not be saved or put into effect, or null.</summary>
    /// <param name="pressAuthor">The caller changes it with a press's right, not a tenant-wide one.</param>
    public async Task<string?> RefusedAsync(string? root, bool pressAuthor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;

        // Twice. The text as sent: every type name anywhere in it, also in places no visitor looks...
        var named = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(root);
            Collect(document.RootElement, named);
        }
        catch (JsonException) { return "The workflow's activities are not valid JSON."; }

        // ...and the activities as Elsa reads them, which is what would run.
        List<IActivity> activities;
        try
        {
            var activity = serializer.Deserialize<IActivity>(root);
            activities = (await visitor.VisitAsync(activity, ct)).Flatten().Select(node => node.Activity).ToList();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return "The workflow's activities cannot be read.";
        }

        var types = named.Concat(activities.Select(a => a.Type)).Distinct(StringComparer.Ordinal).ToList();
        if (types.FirstOrDefault(IsWebRequest) is { } web)
            return $"Workflows may not call web addresses: '{web}' is not allowed.";
        if (activities.OfType<NotFoundActivity>().FirstOrDefault() is { } missing)
            return IsWebRequest(missing.MissingTypeName)
                ? $"Workflows may not call web addresses: '{missing.MissingTypeName}' is not allowed."
                : $"This installation does not run the activity '{missing.MissingTypeName}'.";
        if (pressAuthor && types.FirstOrDefault(t => !PressActivities.Contains(t)) is { } other)
            return $"A press's workflow may not use '{other}'.";
        return null;
    }

    /// <summary>Whether a type is in the list of what a press's author may use.</summary>
    internal static bool IsPressActivity(string type) => PressActivities.Contains(type);

    private static bool IsWebRequest(string type) =>
        type.Contains("HttpRequest", StringComparison.OrdinalIgnoreCase) ||
        type.Contains("HttpEndpoint", StringComparison.OrdinalIgnoreCase) ||
        type.Contains("HttpResponse", StringComparison.OrdinalIgnoreCase) ||
        type.Contains("HttpFile", StringComparison.OrdinalIgnoreCase);

    /// <summary>Activity type names are the "type" values with a dot; an expression's type has none.</summary>
    internal static void Collect(JsonElement element, List<string> types)
    {
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) Collect(item, types);
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name.Equals("type", StringComparison.OrdinalIgnoreCase) &&
                property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } type &&
                type.Contains('.'))
                types.Add(type);
            Collect(property.Value, types);
        }
    }
}
