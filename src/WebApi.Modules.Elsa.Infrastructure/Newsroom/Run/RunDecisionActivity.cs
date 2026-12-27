using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Workflows;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>Whom a question goes to, and what it is about; or how the activity goes on without asking.</summary>
public sealed record Ask(DecisionAssignee? Assignee, WaitStep? Instead)
{
    public Guid? UnitId { get; init; }
    public string? NewReviewer { get; init; }
    public DateTimeOffset? Publication { get; init; }
    /// <summary>Another kind of question than the activity's own (<see cref="RunDecisionActivity.Asks"/>).</summary>
    public string? Kind { get; init; }
    /// <summary>For <see cref="DecisionKinds.PublishChecks"/>: what the publish checks found.</summary>
    public IReadOnlyList<PublishCheckLine>? Checks { get; init; }
    public static Ask Not(WaitStep step) => new(null, step);
}

/// <summary>The command an answer stands for, and how the activity ends once Content carried it out.</summary>
public sealed record Carry(WorkflowCommandBody? Command, string Outcome);

/// <summary>
/// Asks a person, and carries their answer out itself: asking and acting are one activity, so no workflow can wire a
/// person's "yes" to anything but what they were shown. The engine writes the question (<see cref="DecisionKinds"/>),
/// stores what it authorizes with the task (<see cref="RunAuthorization"/>), and builds the command from that task and
/// its answer alone. The deciding user and the task are never inputs.
/// <para>
/// An answer is used once: its command is sent under the task's id, which Content takes only once, and the task is then
/// marked used. It is about the post as the person last saw it: when the post changed since, Content refuses the
/// command and the activity asks again. Content still checks the deciding person's own right.
/// </para>
/// </summary>
public abstract class RunDecisionActivity : RunActivity
{
    public const string Refused = "Refused";

    /// <summary>A used answer that decided nothing: the post had changed, so the question is asked again.</summary>
    private const string AskAgain = "AskAgain";
    private const string Sequence = "askSequence";
    private const string AskedAt = "askedDue";

    /// <summary>How long after the due time the shift's leads are told.</summary>
    public Input<TimeSpan?> LeadAfter { get; set; } = default!;

    /// <summary>How long after the due time the unit's manager is told.</summary>
    public Input<TimeSpan?> ManagerAfter { get; set; } = default!;

    /// <summary>Why Content refused, when the outcome is Refused; the reason a person gave, when they sent it back.</summary>
    public Output<string?> Reason { get; set; } = default!;

    private protected abstract string Kind { get; }

    /// <summary>Whether the question stops mattering when the NewsRoom project is published.</summary>
    private protected virtual bool EndsWithProject => true;

    private protected abstract Task<Ask> PrepareAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, CancellationToken ct);

    /// <summary>How an open question has become moot, or null while it stands. <see cref="AskAnew"/> asks again.</summary>
    private protected abstract Task<string?> MootAsync(ActivityExecutionContext context, RunBindingRow binding,
        PostSnapshot post, RunAuthorization authorization, DecisionAssignee assignee, CancellationToken ct);

    private protected static string AskAnew => AskAgain;

    /// <summary>The kinds of question the activity asks: its own, and any it asks instead (<see cref="Ask.Kind"/>).</summary>
    private protected virtual bool Asks(string kind) => kind == Kind;

    /// <summary>
    /// After an answer whose <see cref="CarryOut"/> was <see cref="AskAnew"/> with no command: the answer is spent, and the
    /// activity waits as this says before it asks again.
    /// </summary>
    private protected virtual Task<WaitStep> SetAsideAsync(ActivityExecutionContext context, RunBindingRow binding,
        RunAuthorization authorization, CancellationToken ct) => Task.FromResult(OnPost(binding).Until(Soon(context)));

    /// <summary>
    /// Content refused the command an answer stood for. Null: the answer ends the activity as <see cref="Refused"/>.
    /// Otherwise the answer is spent as having decided nothing, and the activity waits as this says before it asks again.
    /// </summary>
    private protected virtual Task<WaitStep?> RefusedAsync(ActivityExecutionContext context, RunBindingRow binding,
        RunAuthorization authorization, WorkflowCommandBody command, PlatformAnswer answer, CancellationToken ct) =>
        Task.FromResult<WaitStep?>(null);

    private protected abstract Carry CarryOut(RunAuthorization authorization, string choice,
        IReadOnlyDictionary<string, JsonElement> fields);

    /// <summary>After Content carried a command out. Safe to repeat.</summary>
    private protected virtual Task CarriedOutAsync(ActivityExecutionContext context, RunBindingRow binding, string outcome,
        CancellationToken ct) => Task.CompletedTask;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await PostRunAsync(context, ct);
        var board = context.GetRequiredService<IDecisionBoard>();
        var tenant = Notify.TenantOf(context);

        var sequence = int.TryParse(context.GetProperty<string>(Sequence), out var stored) ? stored : 0;
        var row = await board.FindAsync(tenant, TaskId(context, tenant, sequence), ct);

        // A spent question that decided nothing, or one taken back, is followed by a new one.
        while (row is not null && (row.State == DecisionTaskState.Cancelled || row.UsedOutcome == AskAgain))
        {
            sequence++;
            context.SetProperty(Sequence, sequence.ToString(CultureInfo.InvariantCulture));
            row = await board.FindAsync(tenant, TaskId(context, tenant, sequence), ct);
        }

        if (row?.UsedAt is not null) return Done(context, row.UsedOutcome!);
        if (row?.State == DecisionTaskState.Answered)
        {
            ForgetQuestionWaits(context);
            return await AnsweredAsync(context, binding, row, ct);
        }

        if (EndsWithProject && await ProjectAsync(context, binding.ProjectId, ct) is var project &&
            EndOf(project) is { } end)
        {
            if (row is not null && end.Outcome is not null) await board.CancelAsync(tenant, row.Id, ct);
            return end;
        }

        if (await BoundPostAsync(context, binding, ct) is not { } post) return OnPost(binding).Until(Soon(context));

        if (row is null)
        {
            var ask = await PrepareAsync(context, binding, post, ct);
            if (ask.Instead is { } instead) return instead;

            var authorization = new RunAuthorization(ask.Kind ?? Kind, binding.PostId, binding.PressId, binding.RootInstanceId)
            {
                AskedVersion = post.Version, NewReviewer = ask.NewReviewer, Publication = ask.Publication
            };
            var due = await DueAsync(context, binding, ask.UnitId ?? post.UnitId ?? binding.SectionId, ct);
            var task = new NewDecisionTask(TaskId(context, tenant, sequence), context.WorkflowExecutionContext.Id,
                context.WorkflowExecutionContext.Workflow.Identity.DefinitionId, context.Id,
                DecisionKinds.Question(authorization, post.Title, post.AssigneeId, ask.Checks), ask.Assignee!, due)
            {
                Authorization = authorization.Serialize()
            };
            row = await board.InStoreAsync(tenant, (store, token) => store.CreateAsync(task, token), ct);
            context.SetProperty(AskedAt, (row.DueAt ?? due).ToString("O", CultureInfo.InvariantCulture));
            // A new question gets its own alerts.
            foreach (var flag in new[] { "alertHolder", "alertLead", "alertManager", "alertNobody" })
                context.SetProperty<string?>(flag, null);
            context.AddExecutionLogEntry("Asked", $"Asked to {authorization.Kind} (task {row.Id}).");
        }

        var assignee = row.Assignee;
        var standing = RunAuthorization.Read(row.Authorization!);
        if (await MootAsync(context, binding, post, standing, assignee, ct) is { } moot)
        {
            ForgetQuestionWaits(context);
            await board.CancelAsync(tenant, row.Id, ct);
            return moot == AskAgain ? OnPost(binding).Until(Soon(context)) : Done(context, moot);
        }

        WaitForAnswer(context, row.Id);
        var unit = Guid.TryParse(assignee.UnitId, out var of) ? of : post.UnitId ?? binding.SectionId;
        if (assignee.UnitId is not null) await AlertIfNobodyOnShiftAsync(context, binding, unit, ct);
        var next = row.DueAt is { } dueAt
            ? await EscalateAsync(context, binding, dueAt, After(context, LeadAfter, NewsroomSettings.LeadAfter, 1),
                After(context, ManagerAfter, NewsroomSettings.ManagerAfter, 4),
                assignee.UserId, unit, ct)
            : null;
        var wait = OnPost(binding, Subjects.Unit(unit));
        return next is { } at ? wait.Until(at) : wait;
    }

    private async Task<WaitStep> AnsweredAsync(ActivityExecutionContext context, RunBindingRow binding, DecisionTaskRow row,
        CancellationToken ct)
    {
        var authorization = RunAuthorization.Read(row.Authorization!);
        // The task is this run's own, about its own post: anything else is not carried out.
        if (!Asks(authorization.Kind) || authorization.RunId != binding.RootInstanceId ||
            authorization.PostId != binding.PostId || authorization.PressId != binding.PressId ||
            row.WorkflowInstanceId != context.WorkflowExecutionContext.Id || row.ActivityInstanceId != context.Id)
            throw new InvalidOperationException($"Decision task {row.Id} does not authorize this step.");

        var answer = row.ReadAnswer()!;
        var fields = DecisionSchema.Answered(answer.Fields);
        context.JournalData["Choice"] = answer.Choice;
        context.JournalData["AnsweredBy"] = answer.UserId;
        if (row.AnsweredByActor is { } actor) context.JournalData["AnsweredByActor"] = actor;
        if (fields.TryGetValue(DecisionKinds.Fields.Reason, out var given) && given.ValueKind == JsonValueKind.String)
            context.Set(Reason, given.GetString());

        var carry = CarryOut(authorization, answer.Choice, fields);
        if (carry.Command is not { } command)
        {
            if (carry.Outcome != AskAgain) return Done(context, await SpendAsync(context, row, carry.Outcome, ct));
            var aside = await SetAsideAsync(context, binding, authorization, ct);
            await SpendAsync(context, row, AskAgain, ct);
            return aside;
        }
        if (row.AnsweredVersion is not { } version)
            throw new InvalidOperationException($"Decision task {row.Id} does not say what was decided about.");

        if (Kind == DecisionKinds.TakeDown)
        {
            // Later, when the time given has come; and only the publication the question was about.
            if (DecisionKinds.Time(fields, DecisionKinds.Fields.At) is { } at && at > Now(context))
                return OnPost(binding).Until(at);
            var live = await RunPostAsync(context, binding, ct);
            if (live.PublishedAt != authorization.Publication)
                return Done(context, await SpendAsync(context, row, "Changed", ct));
            version = live.Version;
        }

        command = command with
        {
            CommandId = "decision:" + row.Id,
            ExpectedVersion = version,
            Decision = new CommandDecision(answer.UserId, row.Id)
        };
        var result = await SendAsync(context, binding, command, ct);
        if (result.IsSuccess)
        {
            var outcome = await SpendAsync(context, row, carry.Outcome, ct);
            await CarriedOutAsync(context, binding, outcome, ct);
            return Done(context, outcome);
        }

        if (IsPassing(result)) return OnPost(binding).Until(Soon(context));

        if (result.Status == HttpStatusCode.Conflict &&
            (await RunPostAsync(context, binding, ct)).Version != version)
        {
            // The post changed since the person saw it. Nothing was done; they are asked again.
            context.AddExecutionLogEntry("Stale", $"The post changed since task {row.Id} was answered.");
            await SpendAsync(context, row, AskAgain, ct);
            return OnPost(binding).Until(Soon(context));
        }

        context.Set(Reason, result.Reason());
        context.AddExecutionLogEntry("Refused", result.Reason());
        if (await RefusedAsync(context, binding, authorization, command, result, ct) is { } next)
        {
            await SpendAsync(context, row, AskAgain, ct);
            return next;
        }

        return Done(context, await SpendAsync(context, row, Refused, ct));
    }

    private static Task<string> SpendAsync(ActivityExecutionContext context, DecisionTaskRow row, string outcome,
        CancellationToken ct) =>
        context.GetRequiredService<IDecisionBoard>()
            .InStoreAsync(Notify.TenantOf(context), (store, token) => store.UseAsync(row.Id, outcome, token), ct);

    private static WaitStep Done(ActivityExecutionContext context, string outcome)
    {
        context.JournalData["Outcome"] = outcome;
        return WaitStep.Done(outcome);
    }

    private static string TaskId(ActivityExecutionContext context, string tenant, int sequence) =>
        Digest("authorize", tenant, context.WorkflowExecutionContext.Id, context.Id,
            sequence.ToString(CultureInfo.InvariantCulture));

    private static void ForgetQuestionWaits(ActivityExecutionContext context)
    {
        foreach (var bookmark in context.Bookmarks.Where(b => b.Name == AskUserStimulus.BookmarkName).ToArray())
            context.WorkflowExecutionContext.Bookmarks.Remove(bookmark);
    }

    /// <summary>The bookmark the delivery of the task's answer looks for.</summary>
    private void WaitForAnswer(ActivityExecutionContext context, string taskId)
    {
        var hash = context.GetRequiredService<IStimulusHasher>()
            .Hash(AskUserStimulus.BookmarkName, new AskUserStimulus(taskId));
        if (context.Bookmarks.Any(b => b.Name == AskUserStimulus.BookmarkName && b.Hash == hash)) return;
        ForgetQuestionWaits(context);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = AskUserStimulus.BookmarkName,
            Stimulus = new AskUserStimulus(taskId),
            Callback = OnSignalAsync,
            IncludeActivityInstanceId = false,
            AutoBurn = false,
            AutoComplete = false
        });
    }
}
