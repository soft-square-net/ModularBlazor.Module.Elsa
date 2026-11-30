using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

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
/// </summary>
internal sealed class DecisionService(
    DecisionStore store, IGrantStore grants, IElsaRunner engine, TimeProvider clock, ILogger<DecisionService> logger)
{
    public async Task<DecisionResult> GetAsync(string tenantId, string? userId, string id, CancellationToken ct)
    {
        if (userId is null || await store.FindAsync(id, ct) is not { } row) return DecisionResult.NotFound;
        var may = await MayAnswerAsync(row, userId, ct);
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
        if (!await MayAnswerAsync(row, userId, ct))
            return row.AnsweredBy == userId ? DecisionResult.Closed(row.State) : DecisionResult.NotFound;
        if (row.State != DecisionTaskState.Open) return DecisionResult.Closed(row.State);

        var question = row.ReadQuestion();
        if (answer?.Choice is not { } choice || question.Choices.All(c => c.Key != choice))
            return DecisionResult.Invalid([new(DecisionFieldError.ChoiceField, "unknown-choice")]);
        if (!DecisionSchema.TryRead(question.Schema, out var fields, out _))
            return DecisionResult.Invalid([new("", "wrong-type")]);
        var errors = DecisionSchema.Validate(fields, answer.Fields);
        if (errors.Count > 0) return DecisionResult.Invalid(errors);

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

    private Task<bool> MayAnswerAsync(DecisionTaskRow row, string userId, CancellationToken ct) =>
        DecisionAccess.MayAnswerAsync(row.Assignee, userId, grants, clock.GetUtcNow(), ct);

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
