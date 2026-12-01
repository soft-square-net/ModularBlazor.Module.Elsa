using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Elsa.Workflows.UIHints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>An Ask user bookmark's payload.</summary>
public sealed record AskUserStimulus(string TaskId)
{
    public const string BookmarkName = "ModularBlazor.AskUser";
}

/// <summary>
/// Asks a person to choose, and optionally to fill in a few fields, then goes on through the outcome named after the
/// choice. The person is one user, whoever holds a role on a running shift of a unit when they answer, or, in a module's
/// workflow, whoever may approve the run's record (<see cref="ApproversOf"/>). The question appears in "My work" and
/// opens as the platform's decision dialog.
/// <para>
/// One answer wins. The activity takes the answer from the stored task only: resuming its bookmark through Elsa's API
/// does not answer it. A cancelled activity takes its question back. An answer gives the person no rights: what the
/// workflow does next, it does with its own.
/// </para>
/// </summary>
[Activity("Platform", "Human tasks",
    "Asks one person, a role on a running shift of a unit, or the approvers of a module's record to choose; goes on through the chosen outcome.",
    DisplayName = "Ask user")]
public class AskUser : Activity
{
    // Elsa 3.9.0's name for the input that marks an activity reached through a loop's backward connection.
    private const string BackwardInput = "BackwardConnection";
    private const string BackwardProperty = "platform.reachedBackward";

    [Input(DisplayName = "Approvers of this record (action key)", Category = "Who",
        Description = "In a module's workflow only: the key of the action whose approvers are asked, for example approve. " +
                      "Everyone who may approve this record, in its unit or a unit above, sees the title and message and may answer; " +
                      "the first answer wins. Keep private details out of both. Leave user id, unit id and role permission empty. " +
                      "Written here, not computed.")]
    public Input<string?> ApproversOf { get; set; } = default!;

    [Input(DisplayName = "User id", Description = "The one person to ask. Leave empty to ask a role on a shift.", Category = "Who")]
    public Input<string?> UserId { get; set; } = default!;

    [Input(DisplayName = "Unit id", Description = "With Role permission: the organization unit whose running shift is asked.", Category = "Who")]
    public Input<string?> UnitId { get; set; } = default!;

    [Input(DisplayName = "Role permission",
        Description = "A permission the asked role grants on its shifts, for example content.review. Everyone whose running shift of the unit grants it may answer; the first answer wins.",
        Category = "Who")]
    public Input<string?> RolePermission { get; set; } = default!;

    [Input(DisplayName = "Title (English)", Category = "Question")]
    public Input<string?> Title { get; set; } = default!;

    [Input(DisplayName = "Title (Arabic)", Category = "Question")]
    public Input<string?> TitleAr { get; set; } = default!;

    [Input(DisplayName = "Message (English)", UIHint = InputUIHints.MultiLine, Category = "Question")]
    public Input<string?> Message { get; set; } = default!;

    [Input(DisplayName = "Message (Arabic)", UIHint = InputUIHints.MultiLine, Category = "Question")]
    public Input<string?> MessageAr { get; set; } = default!;

    [Input(DisplayName = "Choices", UIHint = InputUIHints.DynamicOutcomes, Category = "Answer",
        Description = "1 to 8 keys such as approve or send-back. Each is an outcome. Written here, not computed.")]
    public Input<ICollection<string>> Choices { get; set; } = default!;

    [Input(DisplayName = "Choice labels", UIHint = InputUIHints.MultiLine, Category = "Answer",
        Description = """Optional: {"approve":{"en":"Approve","ar":"اعتماد"},"reject":{"en":"Reject","ar":"رفض","destructive":true}}. Written here, not computed.""")]
    public Input<string?> ChoiceLabels { get; set; } = default!;

    [Input(DisplayName = "Fields (JSON Schema)", UIHint = InputUIHints.MultiLine, Category = "Answer",
        Description = "Optional: an object schema of simple fields (text, date, date-time, uri, integer, number, boolean, a choice of strings). Anything else stops publishing. Written here, not computed.")]
    public Input<string?> FieldsSchema { get; set; } = default!;

    [Input(DisplayName = "Due after", Category = "Answer",
        Description = "Optional, for example 04:00:00 or 2.00:00:00. Shown to the person; it does not end the wait: use a timer beside this activity for that.")]
    public Input<string?> DueAfter { get; set; } = default!;

    [Output(DisplayName = "Choice")] public Output<string>? Choice { get; set; }

    [Output(DisplayName = "Answers", Description = "The fields answered, by name.")]
    public Output<IDictionary<string, object>>? Answers { get; set; }

    [Output(DisplayName = "Answered by")] public Output<string>? AnsweredBy { get; set; }

    [Output(DisplayName = "Answered on behalf by", Description = "The real person, when someone answered while acting as the assignee; empty otherwise.")]
    public Output<string>? AnsweredByActor { get; set; }

    [Output(DisplayName = "Answered at")] public Output<DateTimeOffset>? AnsweredAt { get; set; }

    /// <summary>One task per visit of the activity: the same visit run again asks the same question.</summary>
    internal static string TaskId(string tenantId, string workflowInstanceId, string activityInstanceId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{tenantId.Length}:{tenantId}{workflowInstanceId.Length}:{workflowInstanceId}{activityInstanceId}")))[..32];

    internal static string TenantOf(ActivityExecutionContext context) =>
        context.GetRequiredService<ITenantAccessor>().TenantId is { Length: > 0 } tenant
            ? tenant
            : throw new InvalidOperationException("Ask user runs for a tenant only.");

    internal static string TaskIdOf(ActivityExecutionContext context) =>
        TaskId(TenantOf(context), context.WorkflowExecutionContext.Id, context.Id);

    protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (context.ActivityInput.TryGetValue(BackwardInput, out var backward) && backward is true)
            context.SetProperty(BackwardProperty, true);
        return AskAsync(context);
    }

    /// <summary>Asks, or, when a record's approvers cannot be learned now, waits and comes back here.</summary>
    private async ValueTask AskAsync(ActivityExecutionContext context)
    {
        var now = context.GetRequiredService<TimeProvider>().GetUtcNow();
        var approversOf = Text(context, ApproversOf);
        var assignee = new DecisionAssignee
        {
            UserId = Text(context, UserId), UnitId = Text(context, UnitId), Permission = Text(context, RolePermission)
        };
        if (approversOf is null)
        {
            if (!assignee.IsValid)
                throw new InvalidOperationException(
                    "Ask user needs a user id, or a unit id and a role permission, and not both.");
        }
        else if (assignee is not { UserId: null, UnitId: null, Permission: null })
        {
            throw new InvalidOperationException(
                "Ask user asks the approvers of the record, or a user, or a role on a shift: only one.");
        }
        else if (!ApproverSupport.Available)
        {
            throw new InvalidOperationException(ApproverSupport.OldPlatform);
        }

        var problems = new List<string>();
        var question = AskUserDefinition.Question(
            Text(context, Title), Text(context, TitleAr), Text(context, Message), Text(context, MessageAr),
            context.Get(Choices), Text(context, ChoiceLabels), Text(context, FieldsSchema), problems);
        var due = AskUserDefinition.Due(Text(context, DueAfter), problems);
        if (question is null || problems.Count > 0)
            throw new InvalidOperationException("Ask user cannot ask this: " + string.Join(' ', problems));

        var id = TaskIdOf(context);
        var board = context.GetRequiredService<IDecisionBoard>();
        var task = new NewDecisionTask(id, context.WorkflowExecutionContext.Id,
            context.WorkflowExecutionContext.Workflow.Identity.DefinitionId, context.Id, question, assignee,
            due is { } after ? now + after : null) { ActivityId = Id };

        // A visit that ran before has its task: the module is not asked again.
        var row = approversOf is null ? null : await board.FindAsync(TenantOf(context), id, context.CancellationToken);
        var asks = row is null;
        if (asks && approversOf is not null)
        {
            if (await ApproversAsync(context, approversOf) is not { } approvers) return; // waits
            task = task with { Approvers = approvers };
        }

        if (asks)
        {
            task = task with
            {
                Question = await DecisionNotices.AddAsync(context, this, question),
                Record = await RecordAsync(context)
            };
            row = await board.InStoreAsync(TenantOf(context), (store, ct) => store.CreateAsync(task, ct),
                context.CancellationToken);
        }

        await ProviderWait.OverAsync(context);
        context.ClearBookmarks(); // a wait for the module is over

        // The visit ran before and was answered: go straight on.
        if (row!.State == DecisionTaskState.Answered)
        {
            await CompleteAsync(context, row);
            return;
        }

        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = AskUserStimulus.BookmarkName,
            Stimulus = new AskUserStimulus(id),
            Callback = OnResumeAsync,
            IncludeActivityInstanceId = false, // so that the answer finds it by the task alone
            AutoBurn = false,
            AutoComplete = false
        });
        context.AddExecutionLogEntry("Asked", task.Approvers is { } asked
            ? $"Asked the approvers of the record who hold {asked.Permission} (task {id}). " +
              await board.ToldAsync(TenantOf(context), asked.Rule, context.CancellationToken)
            : approversOf is not null
                ? $"Waits for the answer of the record's approvers (task {id})."
                : assignee.UserId is { } user
                    ? $"Asked user {user} (task {id})."
                    : $"Asked the shifts of unit {assignee.UnitId} that grant {assignee.Permission} (task {id}).");
    }

    /// <summary>
    /// In a run that a module's record started: the record's version now, which the answer will be about. Read as late
    /// as can be before the question is stored; a version that arrives after it is not what was asked about.
    /// </summary>
    private static async Task<AskedRecord?> RecordAsync(ActivityExecutionContext context)
    {
        var run = await context.GetRequiredService<IProviderBoard>().FindRunAsync(TenantOf(context),
            context.WorkflowExecutionContext.Id, context.CancellationToken);
        return run is not null && run.DefinitionId == context.WorkflowExecutionContext.Workflow.Identity.DefinitionId
            ? new AskedRecord(run.RecordVersion)
            : null;
    }

    /// <summary>
    /// Who the record's module says may decide, for the run the record started; null after arranging to try again,
    /// because the module cannot be asked now.
    /// </summary>
    private async Task<AskedApprovers?> ApproversAsync(ActivityExecutionContext context, string key)
    {
        var tenant = TenantOf(context);
        var client = context.GetRequiredService<RecordApproversClient>();
        var run = await client.RunAsync(tenant, context.WorkflowExecutionContext.Id, context.CancellationToken);
        if (run is null || run.DefinitionId != context.WorkflowExecutionContext.Workflow.Identity.DefinitionId)
            throw new InvalidOperationException(
                "'Approvers of this record' works only in the workflow that a module's record started.");

        var directory = context.GetRequiredService<ProviderDirectory>();
        await directory.RefreshAsync(context.CancellationToken);
        var resolution = directory.Resolve(run.Domain, run.Module);
        string problem;
        if (resolution.Provider is not { } provider)
        {
            problem = resolution.Problem!;
        }
        else
        {
            var (action, recordType, why) = ApproverActions.Resolve(key, this,
                context.WorkflowExecutionContext.Nodes.Select(n => n.Activity).Distinct().ToList(),
                provider.Provider.Workflows);
            if (action is not null && recordType == run.RecordType)
            {
                var reply = await client.AskAsync(tenant, run, action.Key, action.Version, null, null,
                    context.CancellationToken);
                if (reply.Rule is { } rule && reply.Permission == action.Permission)
                    return new AskedApprovers(action.Key, action.Version, action.Permission, rule);
                problem = reply.Problem ?? $"Module '{run.Module}' changed who may approve '{key}' while it was asked.";
            }
            else
            {
                problem = why ?? $"Action '{key}' is not for records of type '{run.RecordType}'.";
            }
        }

        await ProviderWait.WaitAsync(context, problem,
            context.GetRequiredService<IConfiguration>().GetValue(ProviderActivity.RetrySetting, TimeSpan.FromSeconds(30)),
            AskAsync, ProblemReasons.ApproversUnknown);
        return null;
    }

    private async ValueTask OnResumeAsync(ActivityExecutionContext context)
    {
        var id = TaskIdOf(context);
        var row = await context.GetRequiredService<IDecisionBoard>()
            .FindAsync(TenantOf(context), id, context.CancellationToken);
        if (row?.State == DecisionTaskState.Answered) await CompleteAsync(context, row);
        // Else: somebody resumed the bookmark without an answer. The question stands.
    }

    private async ValueTask CompleteAsync(ActivityExecutionContext context, DecisionTaskRow row)
    {
        var answer = row.ReadAnswer()!;
        Choice?.Set(context, answer.Choice);
        Answers?.Set(context, Values(answer.Fields));
        AnsweredBy?.Set(context, answer.UserId);
        AnsweredByActor?.Set(context, row.AnsweredByActor);
        AnsweredAt?.Set(context, answer.At);
        context.AddExecutionLogEntry("Answered", row.AnsweredByActor is { } actor
            ? $"User {actor}, acting as user {answer.UserId}, answered '{answer.Choice}' at {answer.At:O} (task {row.Id})."
            : $"User {answer.UserId} answered '{answer.Choice}' at {answer.At:O} (task {row.Id}).");
        context.JournalData["Choice"] = answer.Choice;
        context.JournalData["AnsweredBy"] = answer.UserId;
        if (row.AnsweredByActor is { } by) context.JournalData["AnsweredByActor"] = by;

        context.ClearBookmarks();
        // The flowchart counts visits by that mark, but Elsa forgets an activity's input once it has waited.
        if (context.GetProperty<bool>(BackwardProperty)) context.ActivityInput[BackwardInput] = true;
        await context.CompleteActivityWithOutcomesAsync(answer.Choice);
    }

    private static IDictionary<string, object> Values(JsonElement? fields)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var (key, value) in DecisionSchema.Answered(fields))
            result[key] = value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => value.TryGetInt64(out var whole) ? whole : value.GetDecimal(),
                _ => value.GetString()!
            };
        return result;
    }

    private static string? Text(ActivityExecutionContext context, Input<string?>? input) =>
        input is null || context.Get(input) is not { } text || string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
