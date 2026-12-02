using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>What a decision route answers: a task, a refusal, or (neither) nothing there for this caller.</summary>
public sealed record DecisionResult(int Status, DecisionTaskView? Task = null, DecisionProblem? Problem = null)
{
    public static readonly DecisionResult NotFound = new(404);
    public static readonly DecisionResult Unavailable = new(503);
    public static DecisionResult Ok(DecisionTaskView task) => new(200, task);
    public static DecisionResult Closed(DecisionTaskState state) =>
        new(409, Problem: new DecisionProblem(DecisionProblem.Closed) { State = state });
    public static DecisionResult Invalid(IReadOnlyList<DecisionFieldError> errors) =>
        new(400, Problem: new DecisionProblem(DecisionProblem.Invalid) { Errors = errors });
}

/// <summary>
/// Reading and answering a task, for one caller. The caller comes from their token and may answer only as the task's
/// assignee, checked on every call (<see cref="DecisionAccess"/>): no workflow permission and no role of the platform
/// lets anyone else read or answer a task here. In the module's container, in the request's tenant.
/// <para>
/// A task for a record's approvers also asks the record's module, before an answer is stored and when an approver opens
/// it. The module can narrow who qualifies and refuse a choice; it cannot name another permission.
/// </para>
/// </summary>
internal sealed class DecisionService(
    DecisionStore store, IGrantStore grants, IElsaRunner engine, TimeProvider clock, ILogger<DecisionService> logger)
{
    /// <summary>The error code of a choice the record's module refuses from this person.</summary>
    public const string NotAllowed = "not-allowed";

    public async Task<DecisionResult> GetAsync(string tenantId, string? userId, string id, CancellationToken ct,
        string? actorId = null)
    {
        if (userId is null || await store.FindAsync(id, ct) is not { } row) return DecisionResult.NotFound;
        // Opening an approval fetches the module's rule again, so that the list follows a record that moved.
        if (row is { State: DecisionTaskState.Open, Approvers: not null } &&
            await HoldsAsync(row, userId, ct) &&
            await AskModuleAsync(tenantId, row, null, null, ct) is { Rule: { } fresh } &&
            !await store.ChangeApproversAsync(row, fresh, ct))
        {
            if (await store.FindAsync(id, ct) is not { } again) return DecisionResult.NotFound;
            row = again;
        }

        var may = await MayAnswerAsync(row, userId, actorId, ct);
        // What they see now is what an answer to an authorizing question is about.
        if (may && row is { State: DecisionTaskState.Open, Authorization: not null } &&
            await PostVersionAsync(tenantId, row, ct) is { } version)
            await store.SeenAsync(row.Id, userId, version, ct);

        // Whoever answered it may still look at what they said, after the shift too.
        return may || row.AnsweredBy == userId
            ? DecisionResult.Ok(View(row, may))
            : DecisionResult.NotFound;
    }

    /// <summary>
    /// Answers as <paramref name="userId"/>, the assignee. <paramref name="actorId"/> is the real person when the caller
    /// acts as them (impersonation): the row and the run's journal record both.
    /// </summary>
    public async Task<DecisionResult> AnswerAsync(string tenantId, string? userId, string id, DecisionAnswerRequest? answer,
        CancellationToken ct, string? actorId = null)
    {
        if (userId is null || await store.FindAsync(id, ct) is not { } row) return DecisionResult.NotFound;
        var wrong = Wrong(row, answer);
        var refused = false;
        if (row is { State: DecisionTaskState.Open, Approvers: not null })
        {
            // Asked of the module before anything is stored: who may decide now, and whether it refuses this choice.
            if (!await HoldsAsync(row, userId, ct)) return DecisionResult.NotFound;
            var reply = await AskModuleAsync(tenantId, row, wrong is null ? userId : null,
                wrong is null ? answer!.Choice : null, ct);
            if (reply.Rule is not { } fresh)
                return await MayAnswerAsync(row, userId, actorId, ct) ? DecisionResult.Unavailable : DecisionResult.NotFound;
            refused = reply.Refused;
            if (!await store.ChangeApproversAsync(row, fresh, ct))
            {
                if (await store.FindAsync(id, ct) is not { } again) return DecisionResult.NotFound;
                row = again;
                // Still open and not the rule just given: another request changed it. The person tries again.
                if (row.State == DecisionTaskState.Open && row.Approvers != fresh) return DecisionResult.Unavailable;
            }
        }

        if (!await MayAnswerAsync(row, userId, actorId, ct))
            return row.AnsweredBy == userId ? DecisionResult.Closed(row.State) : DecisionResult.NotFound;
        if (row.State != DecisionTaskState.Open) return DecisionResult.Closed(row.State);
        if (wrong is not null) return DecisionResult.Invalid(wrong);
        var choice = answer!.Choice!;
        if (refused)
        {
            logger.LogInformation("The record's module refused an answer of user {UserId} to task {TaskId}.", userId, id);
            return DecisionResult.Invalid([new(DecisionFieldError.ChoiceField, NotAllowed)]);
        }

        // The run may have been cancelled or deleted in a way that told nobody: such a question is taken back.
        var run = await engine.RunInTenantAsync(tenantId,
            (services, token) => services.GetRequiredService<DecisionDelivery>().StateAsync(row, token), ct);
        if (run == DecisionRunState.Ended ||
            (run == DecisionRunState.NotWaiting && await IsSettledAsync(tenantId, row, ct)))
        {
            await store.CancelAsync(id, ct);
            return DecisionResult.Closed((await store.FindAsync(id, ct))?.State ?? DecisionTaskState.Cancelled);
        }

        var answered = DecisionSchema.Answered(answer.Fields);
        int? decidedAbout = null;
        if (row.Authorization is { } stored)
        {
            var authorization = RunAuthorization.Read(stored);
            var missing = DecisionKinds.Check(authorization.Kind, choice, answered, clock.GetUtcNow());
            if (missing.Count > 0) return DecisionResult.Invalid(missing);
            // Publishing despite the publish checks is for whoever holds the override: anyone else who may answer sends
            // the post back or leaves it. Content checks the grant again on the post's own scopes.
            if (DecisionKinds.Overrides(authorization.Kind, choice) && !await HoldsOverrideAsync(userId, ct))
            {
                logger.LogInformation("User {UserId} may not publish despite the publish checks (task {TaskId}).", userId, id);
                return DecisionResult.Invalid([new(DecisionFieldError.ChoiceField, NotAllowed)]);
            }

            decidedAbout = await store.SeenVersionAsync(row.Id, userId, ct) ?? await PostVersionAsync(tenantId, row, ct);
            // Without knowing what was decided about, nothing is recorded: the person answers again later.
            if (decidedAbout is null) return DecisionResult.Unavailable;
        }

        if (!await store.AnswerAsync(row, choice, answered, userId, ct, decidedAbout, actorId))
            return DecisionResult.Closed((await store.FindAsync(id, ct))?.State ?? DecisionTaskState.Cancelled);

        try
        {
            // The answer is stored: from here the caller's request no longer decides whether the workflow hears it.
            await engine.RunInTenantAsync(tenantId, async (services, token) =>
            {
                await services.GetRequiredService<DecisionDelivery>().DeliverAsync(row, token);
                return true;
            }, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The answer of task {TaskId} is stored; the sweep delivers it to the workflow.", id);
        }

        return DecisionResult.Ok(View(row, mayAnswer: false));
    }

    private async Task<int?> PostVersionAsync(string tenantId, DecisionTaskRow row, CancellationToken ct)
    {
        var postId = RunAuthorization.Read(row.Authorization!).PostId;
        try
        {
            return await engine.RunInTenantAsync(tenantId, async (services, token) =>
                (await services.GetRequiredService<ContentModuleApi>().PostAsync(postId, token))?.Version, ct);
        }
        catch (PlatformUnavailableException exception)
        {
            logger.LogWarning(exception, "Content did not say the version of post {PostId} for task {TaskId}.", postId, row.Id);
            return null;
        }
    }

    private Task<bool> MayAnswerAsync(DecisionTaskRow row, string userId, string? actorId, CancellationToken ct)
    {
        if (row.Approvers is not { } rule)
            return DecisionAccess.MayAnswerAsync(row.Assignee, userId, grants, clock.GetUtcNow(), ct);
        return ApproverSupport.Available
            ? RecordApproverRules.MayAnswerAsync(rule, userId, actorId, grants, clock.GetUtcNow(), ct)
            : Task.FromResult(false);
    }

    /// <summary>Whether the user holds <c>content.publish-override</c> now, in any scope.</summary>
    private async Task<bool> HoldsOverrideAsync(string userId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return (await grants.ListAsync(userId, null, ct)).Any(g => g.UserId == userId &&
            g.Permission == PublishChecks.OverridePermission && g.IsActiveAt(now));
    }

    /// <summary>
    /// Whether the user holds the approval's permission now somewhere below the whole tenant: without that no rule can
    /// let them in, and the module is not asked on their account.
    /// </summary>
    private async Task<bool> HoldsAsync(DecisionTaskRow row, string userId, CancellationToken ct)
    {
        if (!ApproverSupport.Available) return false;
        var now = clock.GetUtcNow();
        return (await grants.ListAsync(userId, null, ct)).Any(g => g.UserId == userId &&
            g.Permission == row.AssigneePermission && g.Scope != AccessScope.Tenant && g.IsActiveAt(now));
    }

    /// <summary>
    /// The module's rule for an open approval now. Without one (the module cannot be asked, or its action takes another
    /// permission than when the question was asked) the reply says why.
    /// </summary>
    private async Task<ApproverReply> AskModuleAsync(string tenantId, DecisionTaskRow row, string? userId,
        string? choice, CancellationToken ct)
    {
        var reply = await engine.RunInTenantAsync(tenantId, async (services, token) =>
        {
            var client = services.GetRequiredService<RecordApproversClient>();
            return await client.RunAsync(tenantId, row.WorkflowInstanceId, token) is { } run
                ? await client.AskAsync(tenantId, run, row.ApproversAction!, row.ApproversActionVersion!.Value,
                    userId, choice, token)
                : ApproverReply.Failed("The run is not bound to a record.");
        }, ct);
        if (reply.Rule is not null && reply.Permission != row.AssigneePermission)
            reply = ApproverReply.Failed(
                $"The module's action now takes permission '{reply.Permission}', not '{row.AssigneePermission}'.");
        if (reply.Problem is { } problem)
            logger.LogWarning("Who may approve task {TaskId} could not be learned: {Reason}", row.Id, problem);
        return reply;
    }

    /// <summary>What is wrong with an answer, whoever gives it; null when nothing is.</summary>
    private static IReadOnlyList<DecisionFieldError>? Wrong(DecisionTaskRow row, DecisionAnswerRequest? answer)
    {
        var question = row.ReadQuestion();
        if (answer?.Choice is not { } choice || question.Choices.All(c => c.Key != choice))
            return [new(DecisionFieldError.ChoiceField, "unknown-choice")];
        if (!DecisionSchema.TryRead(question.Schema, out var fields, out _))
            return [new("", "wrong-type")];
        var errors = DecisionSchema.Validate(fields, answer.Fields);
        return errors.Count > 0 ? errors : null;
    }

    private Task<bool> IsSettledAsync(string tenantId, DecisionTaskRow row, CancellationToken ct) =>
        engine.RunInTenantAsync(tenantId,
            (services, _) => Task.FromResult(services.GetRequiredService<DecisionDelivery>().IsSettled(row.CreatedAt)), ct);

    private static DecisionTaskView View(DecisionTaskRow row, bool mayAnswer)
    {
        var question = row.ReadQuestion();
        return new DecisionTaskView(row.Id, question.Titles, question.Choices, row.State)
        {
            Messages = question.Messages,
            Schema = question.Schema,
            DueAt = row.DueAt,
            Run = new DecisionRunRef(DecisionStore.Module, row.WorkflowInstanceId),
            CanAnswer = mayAnswer && row.State == DecisionTaskState.Open,
            Answer = row.ReadAnswer()
        };
    }
}
