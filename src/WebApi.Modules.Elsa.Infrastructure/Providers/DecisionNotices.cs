using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// When an answer will be sent to a module as the answerer's decision, the question says so, in the engine's words: the
/// workflow's author writes the rest of it and could write anything.
/// </summary>
internal static class DecisionNotices
{
    public static async Task<DecisionQuestion> AddAsync(ActivityExecutionContext context, AskUser asking,
        DecisionQuestion question)
    {
        var activities = context.WorkflowExecutionContext.Nodes.Select(n => n.Activity).Distinct().ToList();
        var deciding = activities.OfType<ProviderAction>()
            .Select(action => (Action: action, Step: Written(action.DecisionStep), Choice: Written(action.DecisionChoice)))
            .Where(a => a.Step is not null && a.Choice is not null &&
                        ReferenceEquals(ProviderAction.AskStep(activities, a.Step), asking))
            .ToList();
        if (deciding.Count == 0) return question;

        var tenant = context.GetRequiredService<ITenantAccessor>().TenantId;
        var run = await context.GetRequiredService<IProviderBoard>().FindRunAsync(tenant!,
            context.WorkflowExecutionContext.Id, context.CancellationToken);
        if (run is null) return question; // such a run cannot send the command

        var directory = context.GetRequiredService<ProviderDirectory>();
        var en = new List<string>();
        var ar = new List<string>();
        foreach (var (action, _, key) in deciding)
        {
            var parsed = ProviderTypes.Parse(action.Type, ProviderTypes.ActionPrefix);
            var declared = parsed is { } p
                ? directory.Resolve(run.Domain, p.Module).Provider?.Provider.Workflows.Action(p.Key, action.Version)
                : null;
            var choice = question.Choices.FirstOrDefault(c => c.Key == key);
            en.Add($"If you answer \"{Title(choice?.Titles, "en", key!)}\", it is sent to module '{run.Module}' as your " +
                   $"decision: {Title(declared?.Titles, "en", parsed?.Key ?? action.Type)} ({run.Record}).");
            ar.Add($"إذا أجبت بـ«{Title(choice?.Titles, "ar", key!)}» فستُرسل الإجابة إلى الوحدة '{run.Module}' " +
                   $"بوصفها قرارك: {Title(declared?.Titles, "ar", parsed?.Key ?? action.Type)} ({run.Record}).");
        }

        var messages = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (language, lines) in new[] { ("en", en), ("ar", ar) })
        {
            var written = question.Messages is { } given && given.TryGetValue(language, out var text) ? text + "\n\n" : "";
            messages[language] = written + string.Join('\n', lines);
        }

        return question with { Messages = messages };
    }

    private static string Title(IReadOnlyDictionary<string, string>? titles, string language, string otherwise) =>
        titles is not null && (titles.TryGetValue(language, out var title) || titles.TryGetValue("en", out title))
            ? title
            : otherwise;

    private static string? Written(global::Elsa.Workflows.Models.Input<string?>? input) =>
        input?.Expression?.Value?.ToString() is { Length: > 0 } text ? text.Trim() : null;
}
