using System.Globalization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

// The steps of a run that need no person: what Content lets the engine do on its own (bind, file, assign, report
// progress, publish a post whose scheduled time has come, release the run's locks).

[Activity("SoftSquare.Newsroom", "Newsroom run",
    "Gives the run's post to the run and files it in the project's Section. Sends the project back to moderation when the Section does not serve the post's categories.",
    DisplayName = "File the post")]
[FlowNode(Filed, NeedsModeration, ProjectEnded)]
public sealed class RunFilePost : RunActivity
{
    public const string Filed = "Filed";
    public const string NeedsModeration = "NeedsModeration";

    public Output<string?> Reason { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var project = await ProjectAsync(context, binding.ProjectId, ct);
        if (EndOf(project) is { } end) return end;
        if (ProjectStates.Is(project.State, ProjectStates.NeedsModeration)) return OnPost(binding);
        if (await BoundPostAsync(context, binding, ct) is not { } post) return OnPost(binding).Until(Soon(context));

        var section = project.SectionId ?? binding.SectionId;
        var served = await context.GetRequiredService<OrganizationModuleApi>().CategoriesAsync(section, ct);
        if (served is null ||
            !await context.GetRequiredService<ContentModuleApi>().SectionServesAsync(served, post, ct))
        {
            var reason = served is null
                ? $"The Section {section} is not known to Organization."
                : "None of the post's categories belongs to the Section.";
            context.Set(Reason, reason);
            return await context.GetRequiredService<INewsRoomProjects>().SetStateAsync(
                binding.ProjectId, ProjectStates.NeedsModeration, project.ApprovalNumber, reason, ct)
                ? WaitStep.Done(NeedsModeration)
                : OnPost(binding).Until(Soon(context));
        }

        if (post.UnitId != section)
        {
            var answer = await SendAsync(context, binding, new WorkflowCommandBody(
                CommandId(context, "file:" + section, post.Version), "file-in-unit", post.Version) { UnitId = section }, ct);
            if (!answer.IsSuccess)
            {
                context.JournalData["Waiting"] = answer.Reason();
                return OnPost(binding).Until(Soon(context));
            }
        }

        await AskToReview.ReportAsync(context, binding, ProjectStates.Approved, ProjectStates.InProduction, ct);
        return WaitStep.Done(Filed);
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom run",
    "Runs a content workflow for each content of the post, and waits until every required one is handed in. Optional ones are not waited for; required ones added later are.",
    DisplayName = "Produce the contents")]
[FlowNode(Produced, ProjectEnded)]
public sealed class RunProduceContents : RunActivity
{
    public const string Produced = "Produced";

    /// <summary>The workflow each content runs; the module's default content workflow when empty. A press's workflow
    /// runs a default or one of its own press.</summary>
    public Input<string?> ContentWorkflowId { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var project = await ProjectAsync(context, binding.ProjectId, ct);
        if (EndOf(project) is { } end) return end;
        if (await BoundPostAsync(context, binding, ct) is not { } post) return OnPost(binding).Until(Soon(context));

        var contents = (post.Contents ?? []).Where(c => !c.Archived).ToArray();
        var definition = Value(context, ContentWorkflowId) is { Length: > 0 } given ? given : RunWorkflows.Content;
        var children = context.GetRequiredService<IContentWorkflows>();
        var instances = context.GetRequiredService<IWorkflowInstanceStore>();
        var open = new List<PostContentSnapshot>();
        foreach (var content in contents)
        {
            if (IsHandedIn(content.Stage, content.AcceptedRevision)) continue;
            var child = await children.EnsureContentRunAsync(binding, content.ContentId, content.FieldKey, definition, ct);
            if (content.Required) open.Add(content);

            // A content's run that broke or was cancelled is shown to the moderator; the content is still waited for.
            var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = child }, ct);
            if (instance is { SubStatus: WorkflowSubStatus.Faulted or WorkflowSubStatus.Cancelled } &&
                Once(context, "childFailed:" + content.ContentId.ToString("N")))
                await TellAsync(context,
                    [.. await ManagersAsync(context, binding.SectionId, ct), .. await LeadsAsync(context, binding.SectionId, ct)],
                    "workflow.task-failed", binding,
                    new { contentId = content.ContentId, status = instance.SubStatus.ToString() }, ct);
        }

        if (open.Count == 0) return WaitStep.Done(Produced);
        context.JournalData["Waiting"] = $"{open.Count} required content(s) are not handed in.";
        return OnPost(binding, [.. contents.Select(c => Subjects.Content(c.ContentId))]);
    }

    /// <summary>Content's rule for "processed": the content has an accepted revision.</summary>
    internal static bool IsHandedIn(string stage, int? acceptedRevision) =>
        acceptedRevision is not null || string.Equals(stage, "accepted", StringComparison.OrdinalIgnoreCase);
}

[Activity("SoftSquare.Newsroom", "Newsroom run",
    "The content's task: files it in the section that produces its kind, gives it to someone on shift, passes it on when their shift ends, reminds when it is late, and ends when it is handed in.",
    DisplayName = "Content task")]
[FlowNode(HandedIn, ProjectEnded)]
public sealed class RunContentTask : RunActivity
{
    public const string HandedIn = "HandedIn";
    private const string DueProperty = "contentDue";
    private const string HolderProperty = "holder";
    private const string ShiftProperty = "heldInShift";

    /// <summary>The shift role that produces contents; the module's setting when empty.</summary>
    public Input<string?> RoleKey { get; set; } = default!;

    /// <summary>How long a manager has to assign by hand first.</summary>
    public Input<TimeSpan?> ManagerDelay { get; set; } = default!;

    public Input<TimeSpan?> LeadAfter { get; set; } = default!;
    public Input<TimeSpan?> ManagerAfter { get; set; } = default!;

    /// <summary>How long after the due time a task still not handed in is given to someone else on shift; the module's setting when empty (never when that is empty too).</summary>
    public Input<TimeSpan?> ReassignAfter { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await ContentRunAsync(context, ct);
        var contentId = binding.ContentId!.Value;
        var api = context.GetRequiredService<ContentModuleApi>();
        if (await ProjectEndAsync(context, ct) is { } end) return end;

        var content = await api.ContentAsync(contentId, ct)
            ?? throw new PlatformUnavailableException($"Content does not serve content {contentId}.");
        if (IsOver(content)) return WaitStep.Done(HandedIn);

        // Only the run's own post's contents.
        if (await BoundPostAsync(context, binding, ct) is not { } post) return OnPost(binding).Until(Soon(context));
        if ((post.Contents ?? []).All(c => c.ContentId != contentId || c.Archived)) return WaitStep.Done(HandedIn);

        var settings = context.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        var unit = content.UnitId ?? binding.SectionId;
        if (context.GetProperty<string>(DueProperty) is null)
        {
            var routed = await context.GetRequiredService<IUnitRouter>()
                .RouteAsync(new RouteQuery(content.FieldKey ?? "", post.Categories), ct);
            unit = routed ?? unit;
            var due = await DueAsync(context, binding, unit, ct);
            var filed = await SendAsync(context, binding, new WorkflowCommandBody(
                CommandId(context, "file:" + unit, content.Version), "file-in-unit", content.Version)
            {
                ContentId = contentId, UnitId = unit, DueAt = due
            }, ct);
            if (!filed.IsSuccess) return Waiting(context, binding, content, filed.Reason());

            context.SetProperty(DueProperty, due.ToString("O", CultureInfo.InvariantCulture));
            content = await api.ContentAsync(contentId, ct)
                ?? throw new PlatformUnavailableException($"Content does not serve content {contentId}.");
            unit = content.UnitId ?? unit;
        }

        var dueAt = DateTimeOffset.Parse(context.GetProperty<string>(DueProperty)!, CultureInfo.InvariantCulture);
        var next = await EscalateAsync(context, binding, dueAt, After(context, LeadAfter, NewsroomSettings.LeadAfter, 1),
            After(context, ManagerAfter, NewsroomSettings.ManagerAfter, 4), content.AssigneeId, unit, ct);
        var wait = OnPost(binding, Subjects.Content(contentId), Subjects.Unit(unit));
        if (next is { } at) wait = wait.Until(at);
        var reassignAt = ReassignTime(context, dueAt);
        if (reassignAt is { } when && context.GetProperty<string>(ReassignedProperty) is null) wait = Sooner(wait, when);

        if (content.Lock is { } held && held.ExpiresAt > Now(context) && held.HolderId != content.AssigneeId)
        {
            context.JournalData["Waiting"] = $"Locked by another run or person until {held.ExpiresAt:O}.";
            return wait;
        }

        var shifts = context.GetRequiredService<ShiftsModuleApi>();
        var running = await shifts.RunningAsync(unit, ct);
        var role = Value(context, RoleKey) is { Length: > 0 } key ? key : NewsroomSettings.ContentRoleOf(settings);
        if (content.AssigneeId is { Length: > 0 } late && reassignAt is { } reassignWhen && Now(context) >= reassignWhen &&
            Once(context, ReassignedProperty))
        {
            // Still not handed in this long after it was due: someone else on shift gets it (once; the old holder and the
            // leads are told). Nobody else on shift: the alerts above stand, and it stays where it is.
            if (await ShiftPicker.LeastLoadedAsync(context, running, role, late, ct) is { } other)
            {
                var moved = await SendAsync(context, binding, new WorkflowCommandBody(
                    CommandId(context, "reassign:" + other.UserId, content.Version), "assign", content.Version)
                {
                    ContentId = contentId, AssigneeId = other.UserId, DueAt = dueAt
                }, ct);
                if (!moved.IsSuccess)
                {
                    context.SetProperty<string?>(ReassignedProperty, null); // try again on the next look
                    return Waiting(context, binding, content, moved.Reason());
                }

                Hold(context, other.UserId, other.ShiftId);
                await TellAsync(context, [late, other.UserId, .. await LeadsAsync(context, unit, ct)], TaskReassigned, binding,
                    new { dueAt, from = late, to = other.UserId }, ct);
                return Sooner(wait, Soon(context));
            }
        }

        if (content.AssigneeId is { Length: > 0 } assignee)
        {
            if (running.OrderBy(s => s.Id).FirstOrDefault(s => s.Rota.Any(m => m.UserId == assignee)) is { } on &&
                (context.GetProperty<string>(HolderProperty) != assignee || running.All(s => s.Id.ToString(
                    CultureInfo.InvariantCulture) != context.GetProperty<string>(ShiftProperty))))
            {
                Hold(context, assignee, on.Id);
                return wait;
            }

            // Handed over only when the shift it was held in has ended; work given by hand off shift stays.
            if (context.GetProperty<string>(HolderProperty) != assignee ||
                !int.TryParse(context.GetProperty<string>(ShiftProperty), out var shift) ||
                running.Any(s => s.Id == shift) || !await shifts.HasEndedAsync(shift, ct)) return wait;
        }
        else
        {
            var assignAfter = KeptTime(context, "assignAfter",
                () => Now(context) + (Value(context, ManagerDelay) ?? NewsroomSettings.ManagerDelayOf(settings) ?? TimeSpan.Zero));
            if (Now(context) < assignAfter) return Sooner(wait, assignAfter);
        }

        if (await ShiftPicker.LeastLoadedAsync(context, running, role, content.AssigneeId, ct) is not { } picked)
        {
            await AlertIfNobodyOnShiftAsync(context, binding, unit, ct);
            return Sooner(wait, Soon(context));
        }

        var answer = await SendAsync(context, binding, new WorkflowCommandBody(
            CommandId(context, "assign:" + picked.UserId, content.Version), "assign", content.Version)
        {
            ContentId = contentId, AssigneeId = picked.UserId, DueAt = dueAt
        }, ct);
        if (!answer.IsSuccess) return Waiting(context, binding, content, answer.Reason());
        Hold(context, picked.UserId, picked.ShiftId);
        return Sooner(wait, Soon(context));

        static WaitStep Sooner(WaitStep wait, DateTimeOffset at) =>
            wait.WakeAt is { } set && set < at ? wait : wait.Until(at);
    }

    private static bool IsOver(ContentSnapshot content) =>
        content.ArchivedAt is not null || RunProduceContents.IsHandedIn(content.Stage, content.AcceptedRevision);

    private WaitStep Waiting(ActivityExecutionContext context, RunBindingRow binding, ContentSnapshot content, string why)
    {
        context.JournalData["Waiting"] = why;
        Log(context).LogRefusedAssignment(content.Id, 409, why);
        return OnPost(binding, Subjects.Content(content.Id)).Until(Soon(context));
    }

    public const string TaskReassigned = "workflow.task-reassigned";
    private const string ReassignedProperty = "reassigned";

    /// <summary>
    /// When a late task is given to someone else: the step's own time, else the module setting
    /// (<see cref="NewsroomSettings.ReassignAfter"/>), after the due time; null when it never is.
    /// </summary>
    private DateTimeOffset? ReassignTime(ActivityExecutionContext context, DateTimeOffset due) =>
        (Value(context, ReassignAfter) is { } own && own >= TimeSpan.Zero ? own
            : NewsroomSettings.TimeOf(context.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
                NewsroomSettings.ReassignAfter)) is { } after ? due + after : null;

    private static void Hold(ActivityExecutionContext context, string userId, int shiftId)
    {
        context.SetProperty(HolderProperty, userId);
        context.SetProperty(ShiftProperty, shiftId.ToString(CultureInfo.InvariantCulture));
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom run",
    "Sends the processed post to the desk and gives its review to someone on shift. It takes the review from nobody.",
    DisplayName = "Assign a reviewer")]
[FlowNode(Assigned, Moved, ProjectEnded)]
public sealed class RunAssignReviewer : RunActivity
{
    public const string Assigned = "Assigned";
    public const string Moved = "Moved";
    internal const string DefaultRole = "reviewer";

    /// <summary>The shift role that reviews; "reviewer" when empty.</summary>
    public Input<string?> ReviewerRoleKey { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        if (await ProjectEndAsync(context, ct) is { } end) return end;
        if (await BoundPostAsync(context, binding, ct) is not { } post) return OnPost(binding).Until(Soon(context));
        if (post.State == "InReview") return WaitStep.Done(Assigned);
        if (post.State is not ("Processed" or "Accepted" or "Submitted")) return WaitStep.Done(Moved);

        await AskToReview.ReportAsync(context, binding, ProjectStates.InProduction, ProjectStates.ReadyForDesk, ct);
        var unit = post.UnitId ?? binding.SectionId;
        var wait = OnPost(binding, Subjects.Unit(unit));
        var running = await context.GetRequiredService<ShiftsModuleApi>().RunningAsync(unit, ct);
        var role = Value(context, ReviewerRoleKey) is { Length: > 0 } key ? key : DefaultRole;
        if (await ShiftPicker.LeastLoadedAsync(context, running, role, post.OwnerId, ct) is not { } picked)
        {
            await AlertIfNobodyOnShiftAsync(context, binding, unit, ct);
            return wait.Until(Soon(context));
        }

        var answer = await SendAsync(context, binding, new WorkflowCommandBody(
            CommandId(context, "reviewer:" + picked.UserId, post.Version), "assign", post.Version)
        {
            AssigneeId = picked.UserId
        }, ct);
        if (answer.IsSuccess) return WaitStep.Done(Assigned);
        context.JournalData["Waiting"] = answer.Reason();
        return wait.Until(Soon(context));
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom run",
    "Publishes the scheduled post when its time comes, with the right of whoever scheduled it, checked when they did. Ends with BackToDesk when the schedule is gone.",
    DisplayName = "Publish when due")]
[FlowNode(Published, BackToDesk, ProjectEnded)]
public sealed class RunPublishWhenDue : RunActivity
{
    public const string Published = "Published";
    public const string BackToDesk = "BackToDesk";

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var post = await RunPostAsync(context, binding, ct);
        if (post.State == "Published") return WaitStep.Done(Published);
        if (await ProjectEndAsync(context, ct) is { } end) return end;
        if (post.State != "Scheduled") return WaitStep.Done(BackToDesk);

        var wait = OnPost(binding);
        if (post.ScheduledFor is { } at && at > Now(context)) return wait.Until(at);

        var answer = await SendAsync(context, binding, new WorkflowCommandBody(
            CommandId(context, "publish-due", post.Version), "publish", post.Version), ct);
        if (answer.IsSuccess) return WaitStep.Done(Published);
        context.JournalData["Waiting"] = answer.Reason();
        return wait.Until(Soon(context));
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom run", "Releases the content locks the run holds.",
    DisplayName = "Release the run's locks")]
[FlowNode(Released)]
public sealed class RunReleaseLocks : RunActivity
{
    public const string Released = "Done";

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var post = await RunPostAsync(context, binding, ct);
        if (post.RunId is null) return WaitStep.Done(Released); // never bound: it holds none
        var answer = await SendAsync(context, binding, new WorkflowCommandBody(
            CommandId(context, "release", post.Version), "release-locks", post.Version), ct);
        return answer.IsSuccess ? WaitStep.Done(Released) : OnPost(binding).Until(Soon(context));
    }
}

[Activity("SoftSquare.Newsroom", "Newsroom run", "Tells the post's writer, in the live notifications.",
    DisplayName = "Tell the writer")]
[FlowNode(Sent)]
public sealed class RunNotifyWriter : RunActivity
{
    public const string Sent = "Done";

    public Input<string?> Message { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var post = await RunPostAsync(context, binding, ct);
        if (post.OwnerId is { Length: > 0 } owner)
            await TellAsync(context, [owner], "workflow.notification", binding, new { message = Value(context, Message) }, ct);
        return WaitStep.Done(Sent);
    }
}
