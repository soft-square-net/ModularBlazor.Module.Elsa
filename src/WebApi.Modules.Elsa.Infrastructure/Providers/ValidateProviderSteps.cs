using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Management.Notifications;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// Refuses to publish a workflow whose provider steps could not run: a provider that is not usable now, an action or
/// signal it does not declare, steps of two modules or two kinds of record (a run is about one record), a missing
/// required input, or a decision that no question of this workflow gives. Which step decides, and with which choice,
/// must be written in the activity.
/// </summary>
internal sealed class ValidateProviderSteps(IActivityVisitor visitor, ProviderDirectory directory, IActivityRegistry registry)
    : INotificationHandler<WorkflowDefinitionValidating>
{
    public async Task HandleAsync(WorkflowDefinitionValidating notification, CancellationToken cancellationToken)
    {
        var root = await visitor.VisitAsync(notification.Workflow, cancellationToken);
        var activities = root.Flatten().Select(node => node.Activity).Distinct().ToList();
        var steps = activities.OfType<ProviderActivity>().ToList();
        if (steps.Count == 0) return;
        await directory.RefreshAsync(cancellationToken);

        var modules = new HashSet<string>(StringComparer.Ordinal);
        var recordTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            var problems = new List<string>();
            Check(step, activities, modules, recordTypes, problems);
            var name = string.IsNullOrWhiteSpace(step.Name) ? step.Id : step.Name;
            foreach (var problem in problems)
                notification.ValidationErrors.Add(new WorkflowValidationError($"'{name}': {problem}", step.Id));
        }

        if (modules.Count > 1)
            notification.ValidationErrors.Add(new WorkflowValidationError(
                $"A run is about one module's record; the workflow has steps of {string.Join(" and ", modules)}."));
        if (recordTypes.Count > 1)
            notification.ValidationErrors.Add(new WorkflowValidationError(
                $"A run is about one record; the workflow has steps for {string.Join(" and ", recordTypes)}."));
    }

    private void Check(ProviderActivity step, IReadOnlyList<IActivity> activities, HashSet<string> modules,
        HashSet<string> recordTypes, List<string> problems)
    {
        var isAction = step is ProviderAction;
        var parsed = ProviderTypes.Parse(step.Type, isAction ? ProviderTypes.ActionPrefix : ProviderTypes.SignalPrefix);
        var domain = WorkflowDomains.DomainOf(registry.Find(step.Type, step.Version));
        if (parsed is not var (module, key) || domain is null)
        {
            problems.Add($"'{step.Type}' version {step.Version} is not a step of a provider this installation knows.");
            return;
        }

        modules.Add(module);
        var resolution = directory.Resolve(domain, module);
        if (resolution.Provider is not { } provider)
        {
            problems.Add(resolution.Problem!);
            return;
        }

        if (step is not ProviderAction commanding)
        {
            if (provider.Provider.Workflows.Event(key, step.Version) is { } signal) recordTypes.Add(signal.RecordType);
            else problems.Add($"Module '{module}' does not declare signal '{key}' version {step.Version}.");
            return;
        }

        if (provider.Provider.Workflows.Action(key, step.Version) is not { } action)
        {
            problems.Add($"Module '{module}' does not declare action '{key}' version {step.Version}.");
            return;
        }

        recordTypes.Add(action.RecordType);
        if (action.InputSchema is not null && DecisionSchema.TryRead(action.InputSchema, out var fields, out _))
            foreach (var field in fields.Where(f => f.Required))
                if (!commanding.SyntheticProperties.TryGetValue(ProviderTypes.InputName(field.Key), out var value) ||
                    value is not Input { Expression: not null } input || IsEmpty(input.Expression))
                    problems.Add($"The input '{field.Key}' is required.");

        var written = true;
        var stepName = Written(commanding.DecisionStep, "Decision step", problems, ref written);
        var choice = Written(commanding.DecisionChoice, "Decision choice", problems, ref written);
        if (!written) return;
        if (stepName is null && choice is null)
        {
            if (action.DecisionRequired)
                problems.Add($"Action '{key}' carries out a person's decision: name the Ask user step and the choice.");
            return;
        }

        if (action.DecisionPermission is null) problems.Add($"Action '{key}' takes no decision.");
        else if (stepName is null || choice is null) problems.Add("A decision needs both the step and the choice.");
        else if (ProviderAction.AskStep(activities, stepName) is not { } asked)
            problems.Add($"There is not exactly one Ask user step '{stepName}' in this workflow.");
        else if (AskUserDefinition.Keys(asked.Choices?.Expression?.Value) is not { } choices || !choices.Contains(choice))
            problems.Add($"Ask user step '{stepName}' has no choice '{choice}'.");
    }

    private static bool IsEmpty(Expression expression) =>
        expression.Type is "Literal" or "Object" or "Json" && Text(expression.Value) is null;

    private static string? Written(Input? input, string name, List<string> problems, ref bool all)
    {
        if (input?.Expression is not { } expression) return null;
        if (expression.Type is "Literal" or "Object" or "Json") return Text(expression.Value);
        problems.Add($"{name} must be written in the activity, not computed ({expression.Type}).");
        all = false;
        return null;
    }

    private static string? Text(object? value)
    {
        var text = value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            _ => value.ToString()
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
