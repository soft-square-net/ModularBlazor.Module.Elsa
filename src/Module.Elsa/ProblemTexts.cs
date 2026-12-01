namespace soft.square.net.Module.Elsa;

/// <summary>A workflow problem, as <c>GET api/elsa/problems</c> says it.</summary>
public sealed record Problem(
    string Id, string Kind, string Reason, string Module, string Record, string? Workflow, DateTimeOffset Since,
    DateTimeOffset? ClosedAt, bool CanMarkHandled, string? RunId);

public sealed record ProblemList(IReadOnlyList<Problem> Items, bool ContactsNamed, bool CanNameContacts);

public sealed record ProblemContacts(IReadOnlyList<string> UserIds);

/// <summary>The plain words for the server's codes. Each is a key of the module's texts.</summary>
public static class ProblemTexts
{
    public static string Why(string reason) => reason switch
    {
        "step-failed" => "A step of the workflow failed for good.",
        "nobody-may-approve" => "Nobody can approve this record at the moment.",
        "module-unavailable" => "The workflow cannot use the record's module: it is not set up or not available.",
        "module-no-answer" => "The record's module is not answering.",
        "record-conflict" => "The record's module refused the step as it does not fit the record now. The record may have changed.",
        "module-refused" => "The record's module did not accept the step.",
        "module-answer-unknown" => "The record's module gave an answer the workflow does not understand.",
        "approvers-unknown" => "The workflow cannot find out who may approve this record.",
        "start-no-workflow" => "The workflow cannot start because it has no published version.",
        "start-module" => "A workflow may not be starting: the record's module could not be asked.",
        "start-failed" => "The workflow could not be started.",
        _ => "Something is stopping the workflow."
    };

    public static string WhatNext(string kind) => kind switch
    {
        "failed" => "Find and fix the cause, then mark it handled. This does not restart the workflow.",
        "nobody" => "Someone needs the right to approve this record. This closes by itself.",
        "start" => "After the cause is fixed, a platform operator may need to deliver the start notice again. If it is not needed any more, mark it handled.",
        _ => "The workflow keeps trying. This closes by itself when the step goes through."
    };
}
