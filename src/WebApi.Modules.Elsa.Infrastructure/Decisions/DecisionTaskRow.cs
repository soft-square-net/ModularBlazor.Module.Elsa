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

    /// <summary>The asking activity's id in the workflow; null for a question stored before it was kept.</summary>
    public string? ActivityId { get; set; }

    /// <summary>The question as asked: <see cref="DecisionQuestion"/> as JSON. It never changes.</summary>
    public string Question { get; set; } = "";

    public string? AssigneeUserId { get; set; }
    public string? AssigneeUnitId { get; set; }
    public string? AssigneePermission { get; set; }

    /// <summary>
    /// For a record's approvers: the platform's rule (<c>ApproverRule</c>) as JSON, as the module last gave it; null for
    /// a user or a shift role. <see cref="AssigneePermission"/> then holds the rule's permission, which never changes.
    /// </summary>
    public string? Approvers { get; set; }

    /// <summary>The declared action whose approvers route says who may decide.</summary>
    public string? ApproversAction { get; set; }

    public int? ApproversActionVersion { get; set; }

    /// <summary>
    /// The question was asked in a run that a module's record started, since the engine keeps the version asked about:
    /// the command that carries its answer out acts on <see cref="RecordVersion"/> and no other. False for every other
    /// question, and for one stored before the version was kept. It never changes.
    /// </summary>
    public bool AskedOfRecord { get; set; }

    /// <summary>
    /// The record's version as the engine knew it when the question was asked (<see cref="AskedOfRecord"/>); null when
    /// the module had said none. It never changes.
    /// </summary>
    public long? RecordVersion { get; set; }

    public DateTimeOffset? DueAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public DecisionTaskState State { get; set; }

    /// <summary>Who answered, when and what: the task's history, with <see cref="ClosedAt"/>.</summary>
    public string? Choice { get; set; }
    public string? Fields { get; set; }
    public string? AnsweredBy { get; set; }

    /// <summary>
    /// The real person when the answer was given while acting as <see cref="AnsweredBy"/> (impersonation); null when
    /// they answered themselves.
    /// </summary>
    public string? AnsweredByActor { get; set; }

    /// <summary>When it was answered or cancelled.</summary>
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>When the workflow was seen to have gone on; null while an answer may still have to be delivered.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>
    /// Grows with every change. The concurrency token that makes one answer win, and the work item's sequence.
    /// </summary>
    public long Version { get; set; }

    /// <summary>
    /// What the answer lets the workflow do (<see cref="Newsroom.Run.RunAuthorization"/> as JSON); null for a plain
    /// question. It never changes.
    /// </summary>
    public string? Authorization { get; set; }

    /// <summary>
    /// The post's version the person answered about: as it was when they last opened the question, else when they
    /// answered. The command that carries the answer out expects exactly this version.
    /// </summary>
    public int? AnsweredVersion { get; set; }

    /// <summary>When the authorization was spent, and how the activity went on. An answer is used once.</summary>
    public DateTimeOffset? UsedAt { get; set; }

    public string? UsedOutcome { get; set; }

    /// <summary>
    /// Who may answer. A task for a record's approvers is nobody's on a platform that does not know them.
    /// </summary>
    public DecisionAssignee Assignee => Approvers is not { } rule
        ? new() { UserId = AssigneeUserId, UnitId = AssigneeUnitId, Permission = AssigneePermission }
        : Decisions.ApproverSupport.Available ? RecordApproverRules.Assignee(rule) : new();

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
    DateTimeOffset? DueAt)
{
    public string? Authorization { get; init; }

    /// <summary>The asking activity's id in the workflow.</summary>
    public string? ActivityId { get; init; }

    /// <summary>For a record's approvers; <see cref="Assignee"/> is then empty.</summary>
    public AskedApprovers? Approvers { get; init; }

    /// <summary>For a question in a run that a module's record started: the record as it was asked about.</summary>
    public AskedRecord? Record { get; init; }
}

/// <summary>The record's version when it was asked about; null when its module had said none.</summary>
public sealed record AskedRecord(long? Version);

/// <summary>The declared action whose approvers are asked, and the module's rule for them as JSON.</summary>
public sealed record AskedApprovers(string ActionKey, int ActionVersion, string Permission, string Rule);

/// <summary>
/// The post's version when a person last opened an authorizing question (table <c>decision_views</c>): what they decide
/// about.
/// </summary>
public sealed class DecisionViewRow : ITenantOwned
{
    public string TaskId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public int Version { get; set; }
    public DateTimeOffset At { get; set; }
}
