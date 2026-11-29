using System.Text.Json;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// One question an Ask user activity put to a person (table <c>decision_tasks</c> in the tenant's database). It is the
/// record of the answer: the workflow reads the answer from here and takes nothing from whoever resumes it.
/// </summary>
public sealed class DecisionTaskRow : ITenantOwned
{
    public string Id { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string WorkflowInstanceId { get; set; } = "";
    public string WorkflowDefinitionId { get; set; } = "";
    public string ActivityInstanceId { get; set; } = "";

    /// <summary>The question as asked: <see cref="DecisionQuestion"/> as JSON. It never changes.</summary>
    public string Question { get; set; } = "";

    public string? AssigneeUserId { get; set; }
    public string? AssigneeUnitId { get; set; }
    public string? AssigneePermission { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public DecisionTaskState State { get; set; }

    /// <summary>Who answered, when and what: the task's history, with <see cref="ClosedAt"/>.</summary>
    public string? Choice { get; set; }
    public string? Fields { get; set; }
    public string? AnsweredBy { get; set; }

    /// <summary>When it was answered or cancelled.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>When the workflow was seen to have gone on; null while an answer may still have to be delivered.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>
    /// Grows with every change. The concurrency token that makes one answer win, and the work item's sequence.
    /// </summary>
    public long Version { get; set; }

    public DecisionAssignee Assignee =>
        new() { UserId = AssigneeUserId, UnitId = AssigneeUnitId, Permission = AssigneePermission };

    public DecisionQuestion ReadQuestion() =>
        JsonSerializer.Deserialize<DecisionQuestion>(Question, JsonSerializerOptions.Web)
        ?? throw new InvalidOperationException($"Decision task {Id} has no question.");

    public DecisionAnswerInfo? ReadAnswer() =>
        State == DecisionTaskState.Answered
            ? new DecisionAnswerInfo(Choice!, AnsweredBy!, ClosedAt!.Value) { Fields = ReadJson(Fields) }
            : null;

    private static JsonElement? ReadJson(string? text) =>
        text is null ? null : JsonDocument.Parse(text).RootElement.Clone();
}

/// <summary>What a task asks.</summary>
public sealed record DecisionQuestion(
    IReadOnlyDictionary<string, string> Titles,
    IReadOnlyList<DecisionChoice> Choices)
{
    public IReadOnlyDictionary<string, string>? Messages { get; init; }

    /// <summary>The fields' schema (<see cref="DecisionSchema"/>).</summary>
    public JsonElement? Schema { get; init; }
}

/// <summary>A task an activity wants asked.</summary>
public sealed record NewDecisionTask(
    string Id,
    string WorkflowInstanceId,
    string WorkflowDefinitionId,
    string ActivityInstanceId,
    DecisionQuestion Question,
    DecisionAssignee Assignee,
    DateTimeOffset? DueAt);
