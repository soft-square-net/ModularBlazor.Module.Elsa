using System.Globalization;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

// The questions that authorize a command. Whom each one asks is the engine's: the post's owner, its reviewer, or
// whoever holds the right on a running shift of the post's unit. The answer grants nothing: Content checks the
// person's own right when it carries the command out.

[Activity("SoftSquare.Newsroom", "Newsroom decisions",
    "Asks the post's writer to hand it in, and then marks it processed in their name. Only their own answer takes the post from them.",
    DisplayName = "Ask the writer to hand in")]
[FlowNode(HandedIn, Moved, Refused, ProjectEnded)]
public sealed class AskToHandIn : RunDecisionActivity
{
    public const string HandedIn = "HandedIn";
    public const string Moved = "Moved";

    private protected override string Kind => DecisionKinds.HandIn;

    private static bool Open(PostSnapshot post) => post.State is "Draft" or "Returned" or "Submitted";

    private static string Without(PostSnapshot post) => post.State == "Processed" ? HandedIn : Moved;

    private protected override Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct) =>
        Task.FromResult(!Open(post)
            ? Ask.Not(WaitStep.Done(Without(post)))
            : post.OwnerId is { Length: > 0 } owner
                ? new Ask(new DecisionAssignee { UserId = owner }, null)
                : throw new InvalidOperationException($"Post {post.Id} has no writer to ask."));

    private protected override Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct) =>
        Task.FromResult(!Open(post) ? Without(post) : assignee.UserId != post.OwnerId ? AskAnew : null);

    private protected override Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields) => choice == DecisionKinds.Choices.HandIn
        ? new(new WorkflowCommandBody("", "mark-processed", 0), HandedIn)
        : throw new InvalidOperationException($"'{choice}' is not an answer to this question.");
}

[Activity("SoftSquare.Newsroom", "Newsroom decisions",
    "Asks the post's reviewer to approve it or send it back, and does that in their name. Ends with ReviewerAway when their shift ends or the review moves.",
    DisplayName = "Ask the reviewer")]
[FlowNode(Approved, Returned, ReviewerAway, Refused, ProjectEnded)]
public sealed class AskToReview : RunDecisionActivity
{
    public const string Approved = "Approved";
    public const string Returned = "Returned";
    public const string ReviewerAway = "ReviewerAway";
    private const string HeldIn = "reviewShift";

    private protected override string Kind => DecisionKinds.Review;

    private static string Without(PostSnapshot post) => post.State switch
    {
        "Approved" or "Scheduled" or "Published" => Approved,
        "Returned" => Returned,
        _ => ReviewerAway
    };

    private protected override Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct)
    {
        context.SetProperty<string?>(HeldIn, null);
        return Task.FromResult(post is { State: "InReview", AssigneeId: { Length: > 0 } reviewer }
            ? new Ask(new DecisionAssignee { UserId = reviewer }, null)
            : Ask.Not(WaitStep.Done(Without(post))));
    }

    private protected override async Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct)
    {
        if (post.State != "InReview" || post.AssigneeId != assignee.UserId) return Without(post);

        // The reviewer's shift: remembered when they are seen on one; the review is theirs until it ends.
        var shifts = context.GetRequiredService<ShiftsModuleApi>();
        var running = await shifts.RunningAsync(post.UnitId ?? binding.SectionId, ct);
        if (running.OrderBy(s => s.Id).FirstOrDefault(s => s.Rota.Any(m => m.UserId == assignee.UserId &&
                m is { CheckedInAt: not null, CheckedOutAt: null })) is { } on)
        {
            context.SetProperty(HeldIn, on.Id.ToString(CultureInfo.InvariantCulture));
            return null;
        }

        return int.TryParse(context.GetProperty<string>(HeldIn), out var held) && await shifts.HasEndedAsync(held, ct)
            ? ReviewerAway
            : null;
    }

    private protected override Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields) => choice switch
    {
        DecisionKinds.Choices.Approve => new(new WorkflowCommandBody("", "set-state", 0) { State = "approved" }, Approved),
        DecisionKinds.Choices.Return => new(SendBack(fields), Returned),
        _ => throw new InvalidOperationException($"'{choice}' is not an answer to this question.")
    };

    internal static WorkflowCommandBody SendBack(IReadOnlyDictionary<string, JsonElement> fields) =>
        new("", "set-state", 0)
        {
            State = "returned",
            Reason = fields.TryGetValue(DecisionKinds.Fields.Reason, out var reason) &&
                     reason.ValueKind == JsonValueKind.String ? reason.GetString() : null
        };

    private protected override Task CarriedOutAsync(ActivityExecutionContext context, RunBindingRow binding,
        string outcome, CancellationToken ct) => outcome == Returned
        ? ReportAsync(context, binding, ProjectStates.ReadyForDesk, ProjectStates.InProduction, ct)
        : Task.CompletedTask;

    /// <summary>Tells NewsRoom where the project stands; a refused report is nothing to wait for.</summary>
    internal static async Task ReportAsync(ActivityExecutionContext context, RunBindingRow binding, string from, string to,
        CancellationToken ct)
    {
        var projects = context.GetRequiredService<INewsRoomProjects>();
        if (await projects.GetAsync(binding.ProjectId, ct) is { } project && ProjectStates.Is(project.State, from))
            await projects.SetStateAsync(binding.ProjectId, to, project.ApprovalNumber, null, ct);
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom decisions",
    "Picks someone on shift to take over a review, and asks a person who may hand work over to confirm it.",
    DisplayName = "Ask to hand over the review")]
[FlowNode(HandedOver, Kept, NotNeeded, Refused, ProjectEnded)]
public sealed class AskToHandOver : RunDecisionActivity
{
    public const string HandedOver = "HandedOver";
    public const string Kept = "Kept";
    public const string NotNeeded = "NotNeeded";
    private const string Permission = "content.transfer";

    /// <summary>The shift role that reviews; "reviewer" when empty.</summary>
    public Input<string?> ReviewerRoleKey { get; set; } = default!;

    private protected override string Kind => DecisionKinds.HandOver;

    private protected override async Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct)
    {
        if (post.State != "InReview") return Ask.Not(WaitStep.Done(NotNeeded));
        var unit = post.UnitId ?? binding.SectionId;
        var running = await context.GetRequiredService<ShiftsModuleApi>().RunningAsync(unit, ct);
        var role = Value(context, ReviewerRoleKey) is { Length: > 0 } key ? key : RunAssignReviewer.DefaultRole;
        var others = running
            .Select(s => s with { Rota = s.Rota.Where(m => m.UserId != post.AssigneeId).ToArray() }).ToArray();
        if (await ShiftPicker.LeastLoadedAsync(context, others, role, post.OwnerId, ct) is not { } picked)
        {
            if (Once(context, "alertNoReviewer"))
                await TellAsync(context, await ManagersAsync(context, unit, ct), "workflow.nobody-on-shift", binding,
                    new { unitId = unit, role }, ct);
            return Ask.Not(OnPost(binding, Events.Subjects.Unit(unit)).Until(Soon(context)));
        }

        return new Ask(new DecisionAssignee { UnitId = unit.ToString("N"), Permission = Permission }, null)
        {
            UnitId = unit, NewReviewer = picked.UserId
        };
    }

    private protected override async Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct)
    {
        if (post.State != "InReview" || post.AssigneeId == authorization.NewReviewer) return NotNeeded;
        // The question names who takes over: when they are gone, or the review moved meanwhile, it is asked anew.
        if (post.Version != authorization.AskedVersion) return AskAnew;
        var running = await context.GetRequiredService<ShiftsModuleApi>()
            .RunningAsync(post.UnitId ?? binding.SectionId, ct);
        return running.Any(s => s.Rota.Any(m => m.UserId == authorization.NewReviewer &&
                                                m is { CheckedInAt: not null, CheckedOutAt: null }))
            ? null
            : AskAnew;
    }

    private protected override Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields) => choice switch
    {
        DecisionKinds.Choices.HandOver => new(
            new WorkflowCommandBody("", "assign", 0) { AssigneeId = authorization.NewReviewer }, HandedOver),
        DecisionKinds.Choices.Keep => new(null, Kept),
        _ => throw new InvalidOperationException($"'{choice}' is not an answer to this question.")
    };
}

[Activity("SoftSquare.Newsroom", "Newsroom decisions",
    "Asks someone who may publish, on a running shift of the post's unit, to publish it now, schedule it or send it back, and does that in their name. When Content's publish checks stop it, asks again with what they found: someone who may override publishes anyway with a reason.",
    DisplayName = "Ask to publish")]
[FlowNode(Published, PublishedAskTakeDown, Scheduled, Returned, Moved, Refused, ProjectEnded)]
public sealed class AskToPublish : RunDecisionActivity
{
    public const string Published = "Published";
    public const string PublishedAskTakeDown = "PublishedAskTakeDown";
    public const string Scheduled = "Scheduled";
    public const string Returned = "Returned";
    public const string Moved = "Moved";
    private const string Permission = "content.publish";

    /// <summary>What the publish checks found (<see cref="StoppedByChecks"/>), until the post changes.</summary>
    internal const string StoppedProperty = "publishChecks";

    /// <summary>The version a person left as it was after the checks stopped it: nothing is asked until the post changes.</summary>
    internal const string LeftProperty = "publishChecksLeft";

    private protected override string Kind => DecisionKinds.Publish;

    private protected override bool Asks(string kind) => kind is DecisionKinds.Publish or DecisionKinds.PublishChecks;

    private static bool Open(PostSnapshot post) => post.State is "Approved" or "AwaitingDeskReapproval";

    private static string Without(PostSnapshot post) => post.State switch
    {
        "Published" => Published, "Scheduled" => Scheduled, "Returned" => Returned, _ => Moved
    };

    private protected override Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct)
    {
        if (!Open(post))
        {
            Forget(context);
            return Task.FromResult(Ask.Not(WaitStep.Done(Without(post))));
        }

        // Left as it was: the post has to change first.
        if (context.GetProperty<string>(LeftProperty) == post.Version.ToString(CultureInfo.InvariantCulture))
            return Task.FromResult(Ask.Not(OnPost(binding)));

        var unit = post.UnitId ?? binding.SectionId;
        var stopped = StoppedByChecks.Read(context.GetProperty<string>(StoppedProperty));
        // What the checks found is about the version they checked; a changed post is asked about from the start.
        if (stopped is null || stopped.Version != post.Version)
        {
            Forget(context);
            stopped = null;
        }

        return Task.FromResult(new Ask(new DecisionAssignee { UnitId = unit.ToString("N"), Permission = Permission }, null)
        {
            UnitId = unit, Kind = stopped is null ? null : DecisionKinds.PublishChecks, Checks = stopped?.Lines
        });
    }

    private protected override Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct)
    {
        if (!Open(post)) return Task.FromResult<string?>(Without(post));
        // The findings were about another version: the post is asked about again.
        if (authorization.Kind == DecisionKinds.PublishChecks && post.Version != authorization.AskedVersion)
        {
            Forget(context);
            return Task.FromResult<string?>(AskAnew);
        }

        return Task.FromResult<string?>(null);
    }

    private protected override Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields)
    {
        var published = fields.TryGetValue(DecisionKinds.Fields.TakeDownLater, out var later) && later.ValueKind == JsonValueKind.True
            ? PublishedAskTakeDown
            : Published;
        if (authorization.Kind == DecisionKinds.PublishChecks)
            return choice switch
            {
                DecisionKinds.Choices.PublishAnyway => new(new WorkflowCommandBody("", "publish", 0)
                {
                    OverrideReason = DecisionKinds.OverrideReason(fields)
                }, published),
                DecisionKinds.Choices.ScheduleAnyway => new(new WorkflowCommandBody("", "schedule", 0)
                {
                    PublishAt = DecisionKinds.Time(fields, DecisionKinds.Fields.PublishAt),
                    OverrideReason = DecisionKinds.OverrideReason(fields)
                }, Scheduled),
                DecisionKinds.Choices.Return => new(AskToReview.SendBack(fields), Returned),
                DecisionKinds.Choices.Leave => new(null, AskAnew),
                _ => throw new InvalidOperationException($"'{choice}' is not an answer to this question.")
            };

        return choice switch
        {
            DecisionKinds.Choices.Publish => new(new WorkflowCommandBody("", "publish", 0), published),
            DecisionKinds.Choices.Schedule => new(new WorkflowCommandBody("", "schedule", 0)
            {
                PublishAt = DecisionKinds.Time(fields, DecisionKinds.Fields.PublishAt)
            }, Scheduled),
            DecisionKinds.Choices.Return => new(AskToReview.SendBack(fields), Returned),
            _ => throw new InvalidOperationException($"'{choice}' is not an answer to this question.")
        };
    }

    /// <summary>"Leave it": nothing is asked until the post changes.</summary>
    private protected override Task<WaitStep> SetAsideAsync(ActivityExecutionContext context, RunBindingRow binding,
        RunAuthorization authorization, CancellationToken ct)
    {
        context.SetProperty(LeftProperty, authorization.AskedVersion.ToString(CultureInfo.InvariantCulture));
        context.AddExecutionLogEntry("Left", $"Left as it was after the publish checks stopped version {authorization.AskedVersion}.");
        return Task.FromResult(OnPost(binding).Until(Soon(context)));
    }

    /// <summary>
    /// The publish checks stopped the publish or schedule: the question is asked again with what they found. An override
    /// Content refused (the person does not hold it on this post) asks that question again too, for someone who does.
    /// </summary>
    private protected override Task<WaitStep?> RefusedAsync(ActivityExecutionContext context, RunBindingRow binding,
        RunAuthorization authorization, WorkflowCommandBody command, PlatformAnswer answer, CancellationToken ct)
    {
        if (PublishChecks.Of(answer) is { } lines)
        {
            context.SetProperty(StoppedProperty, new StoppedByChecks(command.ExpectedVersion, lines).Serialize());
            context.SetProperty<string?>(LeftProperty, null);
            context.JournalData["PublishChecks"] = lines.Count;
            context.AddExecutionLogEntry("Stopped by the publish checks",
                $"{lines.Count(l => l.Level != PublishCheckLine.Warning)} finding(s) stop version {command.ExpectedVersion}.");
            return Task.FromResult<WaitStep?>(OnPost(binding).Until(Soon(context)));
        }

        if (command.OverrideReason is not null && answer.Status == HttpStatusCode.Forbidden &&
            authorization.Kind == DecisionKinds.PublishChecks)
            return Task.FromResult<WaitStep?>(OnPost(binding).Until(Soon(context)));

        return Task.FromResult<WaitStep?>(null);
    }

    private protected override Task CarriedOutAsync(ActivityExecutionContext context, RunBindingRow binding,
        string outcome, CancellationToken ct)
    {
        Forget(context);
        return outcome switch
        {
            Returned => AskToReview.ReportAsync(context, binding, ProjectStates.ReadyForDesk, ProjectStates.InProduction, ct),
            Scheduled => AskToReview.ReportAsync(context, binding, ProjectStates.ReadyForDesk, ProjectStates.Scheduled, ct),
            _ => Task.CompletedTask // NewsRoom follows Content's own publication
        };
    }

    private static void Forget(ActivityExecutionContext context)
    {
        context.SetProperty<string?>(StoppedProperty, null);
        context.SetProperty<string?>(LeftProperty, null);
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom decisions",
    "Asks someone who may publish whether, and when, to take the published post offline, and does that in their name at the time they give.",
    DisplayName = "Ask to take down")]
[FlowNode(TakenDown, Kept, Changed, NotNeeded, Refused)]
public sealed class AskToTakeDown : RunDecisionActivity
{
    public const string TakenDown = "TakenDown";
    public const string Kept = "Kept";
    public const string Changed = "Changed";
    public const string NotNeeded = "NotNeeded";
    private const string Permission = "content.publish";

    private protected override string Kind => DecisionKinds.TakeDown;

    // The publication itself ends the NewsRoom project; this comes after it.
    private protected override bool EndsWithProject => false;

    private protected override Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct)
    {
        if (post is not { State: "Published", PublishedAt: { } publication })
            return Task.FromResult(Ask.Not(WaitStep.Done(NotNeeded)));
        var unit = post.UnitId ?? binding.SectionId;
        return Task.FromResult(new Ask(new DecisionAssignee { UnitId = unit.ToString("N"), Permission = Permission }, null)
        {
            UnitId = unit, Publication = publication
        });
    }

    private protected override Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct) =>
        Task.FromResult(post.PublishedAt != authorization.Publication ? Changed : null);

    private protected override Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields) => choice switch
    {
        DecisionKinds.Choices.TakeDown => new(new WorkflowCommandBody("", "unpublish", 0), TakenDown),
        DecisionKinds.Choices.Keep => new(null, Kept),
        _ => throw new InvalidOperationException($"'{choice}' is not an answer to this question.")
    };
}
