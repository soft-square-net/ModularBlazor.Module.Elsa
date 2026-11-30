using System.Globalization;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Management.Notifications;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Contracts.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>What an Ask user activity may be made to ask: checked when a workflow is published, and again when it runs.</summary>
internal static class AskUserDefinition
{
    private const int MaxTitle = 200;
    private const int MaxMessage = 2000;

    /// <summary>The question, or null with what is wrong in <paramref name="problems"/>.</summary>
    public static DecisionQuestion? Question(string? title, string? titleAr, string? message, string? messageAr,
        ICollection<string>? choices, string? choiceLabels, string? fieldsSchema, List<string> problems)
    {
        var before = problems.Count;
        if (title is null) problems.Add("The English title is needed.");
        if (title?.Length > MaxTitle || titleAr?.Length > MaxTitle) problems.Add($"A title is at most {MaxTitle} characters.");
        if (message?.Length > MaxMessage || messageAr?.Length > MaxMessage)
            problems.Add($"A message is at most {MaxMessage} characters.");

        var asked = Choices(choices, choiceLabels, problems);
        var schema = Schema(fieldsSchema, problems);
        if (problems.Count != before) return null;

        return new DecisionQuestion(ByLanguage(title, titleAr)!, asked)
        {
            Messages = ByLanguage(message, messageAr),
            Schema = schema
        };
    }

    public static TimeSpan? Due(string? text, List<string> problems)
    {
        if (text is null) return null;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var after) && after > TimeSpan.Zero &&
            after <= TimeSpan.FromDays(365))
            return after;
        problems.Add("Due after is a time span such as 04:00:00 or 2.00:00:00, at most a year.");
        return null;
    }

    public static List<DecisionChoice> Choices(ICollection<string>? keys, string? labels, List<string> problems)
    {
        var result = new List<DecisionChoice>();
        if (keys is null || keys.Count is 0 or > DecisionTasks.MaxChoices)
        {
            problems.Add($"Give 1 to {DecisionTasks.MaxChoices} choices.");
            return result;
        }
        foreach (var key in keys.Where(k => !DecisionTasks.IsValidChoiceKey(k)))
            problems.Add($"'{key}' is not a choice key: a letter, then letters, digits, '-' or '_', at most {DecisionTasks.MaxChoiceKey}.");
        if (keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Count) problems.Add("Two choices have the same key.");

        var given = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (labels is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(labels);
                if (document.RootElement.ValueKind != JsonValueKind.Object) problems.Add("Choice labels are a JSON object.");
                else
                    foreach (var label in document.RootElement.EnumerateObject())
                        given[label.Name] = label.Value.Clone();
            }
            catch (JsonException)
            {
                problems.Add("Choice labels are not valid JSON.");
            }
        }
        foreach (var unknown in given.Keys.Where(k => !keys.Contains(k)))
            problems.Add($"Choice labels name '{unknown}', which is not a choice.");

        foreach (var key in keys)
        {
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            var destructive = false;
            if (given.TryGetValue(key, out var label))
            {
                if (label.ValueKind != JsonValueKind.Object) problems.Add($"The label of '{key}' is a JSON object.");
                else
                    foreach (var part in label.EnumerateObject())
                        if (part.Name is "en" or "ar" && part.Value.ValueKind == JsonValueKind.String &&
                            part.Value.GetString() is { Length: > 0 and <= MaxTitle } text)
                            titles[part.Name] = text;
                        else if (part.Name == "destructive" && part.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                            destructive = part.Value.GetBoolean();
                        else problems.Add($"The label of '{key}' takes en and ar texts, and destructive (true or false).");
            }
            if (!titles.ContainsKey("en")) titles["en"] = Readable(key);
            result.Add(new DecisionChoice(key, titles) { Destructive = destructive });
        }

        return result;
    }

    public static JsonElement? Schema(string? text, List<string> problems)
    {
        if (text is null) return null;
        JsonElement schema;
        try
        {
            using var document = JsonDocument.Parse(text);
            schema = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            problems.Add("The fields are not valid JSON.");
            return null;
        }
        if (DecisionSchema.TryRead(schema, out _, out var found)) return schema;
        problems.AddRange(found);
        return null;
    }

    /// <summary>The choice keys, however the value is kept: a list, or the JSON text of one.</summary>
    internal static ICollection<string>? Keys(object? value)
    {
        if (value is IEnumerable<string> list) return [.. list];
        var text = value switch
        {
            string written => written,
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement element => element.GetRawText(),
            null => null,
            _ => JsonSerializer.Serialize(value)
        };
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<string>>(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Readable(string key)
    {
        var text = key.Replace('-', ' ').Replace('_', ' ').Trim();
        return text.Length == 0 ? key : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private static Dictionary<string, string>? ByLanguage(string? en, string? ar)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (en is not null) result["en"] = en;
        if (ar is not null) result["ar"] = ar;
        return result.Count == 0 ? null : result;
    }
}

/// <summary>
/// Refuses to publish a workflow whose Ask user could not ask: no or two kinds of assignee, no title, bad choices, or a
/// field the decision dialog does not have. Choices, labels, fields and the due time must be written in the activity:
/// a computed one could not be checked now, and would fail later with somebody waiting.
/// </summary>
internal sealed class ValidateAskUser(IActivityVisitor visitor) : INotificationHandler<WorkflowDefinitionValidating>
{
    public async Task HandleAsync(WorkflowDefinitionValidating notification, CancellationToken cancellationToken)
    {
        var root = await visitor.VisitAsync(notification.Workflow, cancellationToken);
        foreach (var activity in root.Flatten().Select(node => node.Activity).OfType<AskUser>().Distinct())
        {
            var problems = new List<string>();
            Check(activity, problems);
            var name = string.IsNullOrWhiteSpace(activity.Name) ? activity.Id : activity.Name;
            foreach (var problem in problems)
                notification.ValidationErrors.Add(new WorkflowValidationError($"Ask user '{name}': {problem}", activity.Id));
        }
    }

    private static void Check(AskUser activity, List<string> problems)
    {
        var user = Given(activity.UserId);
        var unit = Given(activity.UnitId);
        var permission = Given(activity.RolePermission);
        if (Given(activity.ApproversOf))
        {
            // Which action, and whether the platform knows approvers, is checked with the provider's steps.
            if (user || unit || permission)
                problems.Add("Ask the approvers of the record, or a user, or a role on a shift: only one.");
        }
        else if (!((user && !unit && !permission) || (!user && unit && permission)))
        {
            problems.Add("Give a user id, or a unit id and a role permission, and not both.");
        }
        if (!Given(activity.Title)) problems.Add("The English title is needed.");

        var written = true;
        var choices = Written(activity.Choices, "Choices", problems, ref written);
        var labels = Written(activity.ChoiceLabels, "Choice labels", problems, ref written);
        var schema = Written(activity.FieldsSchema, "Fields", problems, ref written);
        var due = Written(activity.DueAfter, "Due after", problems, ref written);
        if (!written) return;

        AskUserDefinition.Choices(AskUserDefinition.Keys(choices), AsText(labels), problems);
        AskUserDefinition.Schema(AsText(schema), problems);
        AskUserDefinition.Due(AsText(due), problems);
    }

    /// <summary>Whether an input has anything: a computed one counts, an empty written one does not.</summary>
    private static bool Given(Input? input) =>
        input?.Expression is { } expression &&
        (!IsWritten(expression.Type) || AsText(expression.Value) is not null);

    private static bool IsWritten(string type) => type is "Literal" or "Object" or "Json";

    private static object? Written(Input? input, string name, List<string> problems, ref bool all)
    {
        if (input?.Expression is not { } expression) return null;
        if (IsWritten(expression.Type)) return expression.Value;
        problems.Add($"{name} must be written in the activity, not computed ({expression.Type}).");
        all = false;
        return null;
    }

    private static string? AsText(object? value) => value switch
    {
        null => null,
        string text => string.IsNullOrWhiteSpace(text) ? null : text.Trim(),
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement { ValueKind: JsonValueKind.String } element => AsText(element.GetString()),
        JsonElement element => element.GetRawText(),
        _ => JsonSerializer.Serialize(value)
    };
}
