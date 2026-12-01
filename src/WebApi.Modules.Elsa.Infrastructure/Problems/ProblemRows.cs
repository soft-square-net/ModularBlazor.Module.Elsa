using soft.square.net.WebApi.SharedKernel;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <summary>What sort of problem a record's workflow has.</summary>
public static class ProblemKinds
{
    /// <summary>A step failed for good. It stays until someone marks it handled.</summary>
    public const string Failed = "failed";

    /// <summary>A question for a record's approvers that nobody may answer.</summary>
    public const string Nobody = "nobody";

    /// <summary>A step that has waited too long for a reason that is not normal.</summary>
    public const string Waiting = "waiting";

    /// <summary>A start notice that could not be acted on for too long. It may be marked handled.</summary>
    public const string Start = "start";
}

/// <summary>
/// Why, as a code the client words in the reader's language. Nothing a module answered is stored or shown: its words may
/// hold the record's content.
/// </summary>
public static class ProblemReasons
{
    public const string StepFailed = "step-failed";
    public const string NobodyMayApprove = "nobody-may-approve";
    public const string ModuleUnavailable = "module-unavailable";
    public const string ModuleNoAnswer = "module-no-answer";
    public const string RecordConflict = "record-conflict";
    public const string ModuleRefused = "module-refused";
    public const string ModuleAnswerUnknown = "module-answer-unknown";
    public const string ApproversUnknown = "approvers-unknown";
    public const string StartNoWorkflow = "start-no-workflow";
    public const string StartModule = "start-module";
    public const string StartFailed = "start-failed";
}

/// <summary>
/// A problem of one record's workflow (table <c>workflow_problems</c>). While <see cref="RaisedAt"/> is empty it is only
/// being watched: nobody is shown it. One row is open for a <see cref="Key"/> at a time.
/// </summary>
public sealed class WorkflowProblemRow : ITenantOwned
{
    public string Id { get; set; } = "";
    public string TenantId { get; set; } = "";

    /// <summary>What the problem is of: a step's wait, a question, a run or a start notice.</summary>
    public string Key { get; set; } = "";

    public string Kind { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Module { get; set; } = "";

    /// <summary>The record's reference, <c>module:type:id</c>.</summary>
    public string Record { get; set; } = "";

    public string? DefinitionId { get; set; }
    public string? WorkflowName { get; set; }

    /// <summary>The run; empty for a start that has none yet.</summary>
    public string? InstanceId { get; set; }

    /// <summary>For a start, the notice's occurrence.</summary>
    public string? Occurrence { get; set; }

    /// <summary>When it was first seen.</summary>
    public DateTimeOffset Since { get; set; }

    public DateTimeOffset? RaisedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Who marked it handled; empty when it closed by itself.</summary>
    public string? HandledBy { get; set; }

    public int Version { get; set; }
}

/// <summary>A person the tenant named to hear of workflow problems (table <c>workflow_problem_contacts</c>).</summary>
public sealed class ProblemContactRow : ITenantOwned
{
    public string UserId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public string AddedBy { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
}

/// <summary>
/// One contact's "My work" item of one problem (table <c>workflow_problem_alerts</c>): one for each of the two, however
/// long the problem lasts.
/// </summary>
public sealed class ProblemAlertRow : ITenantOwned
{
    public string ProblemId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string TenantId { get; set; } = "";
    public ProblemAlertState State { get; set; }

    /// <summary>The work item's place in its history, and the concurrency token.</summary>
    public int Sequence { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public enum ProblemAlertState
{
    /// <summary>In the person's list.</summary>
    Open,
    /// <summary>The problem is over.</summary>
    Closed,
    /// <summary>The person is no longer a contact: the item left their list.</summary>
    Removed
}
