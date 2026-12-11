using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.WorkItems;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// The tenant's decision tasks. Every change goes into the database together with its work-item event (the outbox), so
/// "My work" never misses one.
/// </summary>
public sealed class DecisionStore(WorkflowEventsDbContext db, IIntegrationEvents events, TimeProvider clock)
{
    public const string Module = "elsa";

    public Task<DecisionTaskRow?> FindAsync(string id, CancellationToken ct) =>
        db.Set<DecisionTaskRow>().FirstOrDefaultAsync(t => t.Id == id, ct);

    /// <summary>When the open questions of a run are due, by the activity that asked: the earliest of each. A question
    /// without a due time is not listed.</summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> OpenDueAsync(string workflowInstanceId,
        CancellationToken ct) =>
        (await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.WorkflowInstanceId == workflowInstanceId && t.State == DecisionTaskState.Open && t.DueAt != null)
            .Select(t => new { t.ActivityInstanceId, t.DueAt })
            .ToListAsync(ct))
        .GroupBy(t => t.ActivityInstanceId, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.Min(t => t.DueAt!.Value), StringComparer.Ordinal);

    /// <summary>
    /// Adds the task unless it is there: an activity that runs again after a crash asks the same question once. Returns
    /// the stored one.
    /// </summary>
    public async Task<DecisionTaskRow> CreateAsync(NewDecisionTask task, CancellationToken ct)
    {
        if (await FindAsync(task.Id, ct) is { } existing) return existing;

        var row = new DecisionTaskRow
        {
            Id = task.Id,
            WorkflowInstanceId = task.WorkflowInstanceId,
            WorkflowDefinitionId = task.WorkflowDefinitionId,
            ActivityInstanceId = task.ActivityInstanceId,
            ActivityId = task.ActivityId,
            Question = JsonSerializer.Serialize(task.Question, JsonSerializerOptions.Web),
            AssigneeUserId = task.Assignee.UserId,
            AssigneeUnitId = AsShiftsWrite(task.Assignee.UnitId),
            AssigneePermission = task.Approvers?.Permission ?? task.Assignee.Permission,
            Approvers = task.Approvers?.Rule,
            ApproversAction = task.Approvers?.ActionKey,
            ApproversActionVersion = task.Approvers?.ActionVersion,
            Authorization = task.Authorization,
            AskedOfRecord = task.Record is not null,
            RecordVersion = task.Record?.Version,
            DueAt = task.DueAt?.ToUniversalTime(),
            CreatedAt = clock.GetUtcNow(),
            State = DecisionTaskState.Open,
            Version = 1
        };
        db.Add(row);
        events.PublishWorkItemAssigned(Snapshot(row, task.Question), null);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Another replica added it meanwhile.
            db.ChangeTracker.Clear();
            if (await FindAsync(task.Id, ct) is { } added) return added;
            throw;
        }

        return row;
    }

    /// <summary>
    /// A unit's id as the shift grants write it in their scope (<c>unit:{32 hex digits}</c>). Who may answer
    /// (<see cref="DecisionAccess"/>) and "My work" compare it as text, while a run's variables, and whoever writes a
    /// workflow, may give it with dashes. Another way of writing the same id names the same unit; any other text stays.
    /// </summary>
    private static string? AsShiftsWrite(string? unitId) => Guid.TryParse(unitId, out var id) ? id.ToString("N") : unitId;

    /// <summary>
    /// Open questions whose unit may be written in another way than the shifts write it, a page at a time by id: those
    /// stored before <see cref="CreateAsync"/> rewrote it. See <see cref="RewriteUnitAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<DecisionTaskRow>> OpenWithDashedUnitAsync(string afterId, int take,
        CancellationToken ct) =>
        await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.State == DecisionTaskState.Open && t.AssigneeUnitId != null && t.AssigneeUnitId.Contains("-") &&
                        string.Compare(t.Id, afterId) > 0)
            .OrderBy(t => t.Id)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>
    /// Writes an open question's unit as the shifts do, and tells "My work", which keeps its own copy: until then the
    /// people asked neither see the task nor may answer it. False when there is nothing to change.
    /// </summary>
    public async Task<bool> RewriteUnitAsync(string id, CancellationToken ct)
    {
        if (await FindAsync(id, ct) is not { State: DecisionTaskState.Open } row) return false;
        var unit = AsShiftsWrite(row.AssigneeUnitId);
        if (unit == row.AssigneeUnitId) return false;
        row.AssigneeUnitId = unit;
        row.Version++;
        events.PublishWorkItemAssigned(Snapshot(row, row.ReadQuestion()), row.Assignee.ToWorkItemAssignee());
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); // changed by another request first; the next sweep looks again
            return false;
        }
    }

    /// <summary>
    /// Keeps the module's new rule for an open question and tells "My work", whose list follows it. False when the task
    /// was changed by another request first; what was read is then dropped and has to be read again.
    /// </summary>
    public async Task<bool> ChangeApproversAsync(DecisionTaskRow row, string rule, CancellationToken ct)
    {
        if (row.State != DecisionTaskState.Open || row.Approvers is null || row.Approvers == rule) return true;
        var before = row.Assignee.ToWorkItemAssignee();
        row.Approvers = rule;
        row.Version++;
        events.PublishWorkItemAssigned(Snapshot(row, row.ReadQuestion()), before);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>
    /// Records the answer, unless the task was closed meanwhile: the first one wins. <paramref name="actorId"/> is the
    /// real person when someone answered while acting as <paramref name="userId"/>.
    /// </summary>
    public Task<bool> AnswerAsync(DecisionTaskRow row, string choice, IReadOnlyDictionary<string, JsonElement> fields,
        string userId, CancellationToken ct, int? version = null, string? actorId = null) =>
        CloseAsync(row, DecisionTaskState.Answered, r =>
        {
            r.AnsweredVersion = version;
            r.Choice = choice;
            r.Fields = fields.Count == 0 ? null : JsonSerializer.Serialize(fields, JsonSerializerOptions.Web);
            r.AnsweredBy = userId;
            r.AnsweredByActor = actorId;
        }, ct);

    /// <summary>Takes back a question nobody answered. False when it was closed already, or is not there.</summary>
    public async Task<bool> CancelAsync(string id, CancellationToken ct) =>
        await FindAsync(id, ct) is { } row && await CloseAsync(row, DecisionTaskState.Cancelled, _ => { }, ct);

    /// <summary>Takes back every question of a run that is over. Returns how many.</summary>
    public async Task<int> CancelRunAsync(string workflowInstanceId, CancellationToken ct)
    {
        var open = await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.WorkflowInstanceId == workflowInstanceId && t.State == DecisionTaskState.Open)
            .Select(t => t.Id)
            .ToListAsync(ct);
        var cancelled = 0;
        foreach (var id in open)
            if (await CancelAsync(id, ct)) cancelled++;
        return cancelled;
    }

    /// <summary>Notes the version a person sees now, for the answer they may give.</summary>
    public async Task SeenAsync(string taskId, string userId, int version, CancellationToken ct)
    {
        var view = await db.Set<DecisionViewRow>().FirstOrDefaultAsync(v => v.TaskId == taskId && v.UserId == userId, ct);
        if (view is null) db.Add(view = new DecisionViewRow { TaskId = taskId, UserId = userId });
        view.Version = version;
        view.At = clock.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // the same person opened it twice at once
        }
    }

    public async Task<int?> SeenVersionAsync(string taskId, string userId, CancellationToken ct) =>
        await db.Set<DecisionViewRow>().AsNoTracking().Where(v => v.TaskId == taskId && v.UserId == userId)
            .Select(v => (int?)v.Version).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Spends an answered task's authorization, once. Returns the outcome that stands: the first one stored.
    /// </summary>
    public async Task<string> UseAsync(string id, string outcome, CancellationToken ct)
    {
        var row = await FindAsync(id, ct) ?? throw new InvalidOperationException($"Decision task {id} is gone.");
        if (row.UsedAt is not null) return row.UsedOutcome!;
        row.UsedAt = clock.GetUtcNow();
        row.UsedOutcome = outcome;
        row.Version++;
        try
        {
            await db.SaveChangesAsync(ct);
            return outcome;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return await UseAsync(id, outcome, ct);
        }
    }

    /// <summary>
    /// The newest question that one step of a run asked, by the step's id in the workflow, whatever became of it: an
    /// older answer says nothing once the step asked again.
    /// </summary>
    public async Task<DecisionTaskRow?> LatestOfStepAsync(string workflowInstanceId, string activityId,
        CancellationToken ct) =>
        await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.WorkflowInstanceId == workflowInstanceId && t.ActivityId == activityId)
            .OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.ClosedAt)
            .FirstOrDefaultAsync(ct);

    /// <summary>Takes back the open questions of one activity of a run.</summary>
    public async Task CancelActivityAsync(string workflowInstanceId, string activityInstanceId, CancellationToken ct)
    {
        var open = await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.WorkflowInstanceId == workflowInstanceId && t.ActivityInstanceId == activityInstanceId &&
                        t.State == DecisionTaskState.Open)
            .Select(t => t.Id)
            .ToListAsync(ct);
        foreach (var id in open) await CancelAsync(id, ct);
    }

    private async Task<bool> CloseAsync(DecisionTaskRow row, DecisionTaskState state, Action<DecisionTaskRow> change,
        CancellationToken ct)
    {
        if (row.State != DecisionTaskState.Open) return false;
        row.State = state;
        row.ClosedAt = clock.GetUtcNow();
        row.Version++;
        change(row);
        events.PublishWorkItemStateChanged(Snapshot(row, row.ReadQuestion()), DecisionTasks.OpenState);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Closed by another request first. What was staged here, the event included, is dropped.
            db.ChangeTracker.Clear();
            return false;
        }
    }

    public async Task MarkDeliveredAsync(string id, CancellationToken ct)
    {
        if (await FindAsync(id, ct) is not { DeliveredAt: null } row) return;
        row.DeliveredAt = clock.GetUtcNow();
        row.Version++;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear(); // marked by another replica
        }
    }

    /// <summary>Answers the workflow may not have heard of yet, the oldest first.</summary>
    public async Task<IReadOnlyList<DecisionTaskRow>> UndeliveredAsync(DateTimeOffset answeredBefore, int take,
        CancellationToken ct) =>
        await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.State == DecisionTaskState.Answered && t.DeliveredAt == null && t.ClosedAt < answeredBefore)
            .OrderBy(t => t.ClosedAt)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>
    /// Open questions old enough to be looked at, a page at a time by id (<paramref name="afterId"/>): many may wait for
    /// days, and every one gets its turn.
    /// </summary>
    public async Task<IReadOnlyList<DecisionTaskRow>> OpenAsync(DateTimeOffset createdBefore, string afterId, int take,
        CancellationToken ct) =>
        await db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.State == DecisionTaskState.Open && t.CreatedAt < createdBefore && string.Compare(t.Id, afterId) > 0)
            .OrderBy(t => t.Id)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>
    /// The open questions, those past their due time first when <paramref name="overdueOnly"/> is off too: due ones by
    /// due time, then the ones with no due time by age. With <paramref name="overdueOnly"/> only those due before
    /// <paramref name="now"/>.
    /// </summary>
    public async Task<(IReadOnlyList<DecisionTaskRow> Rows, int Total)> OpenPageAsync(bool overdueOnly,
        DateTimeOffset now, int skip, int take, CancellationToken ct)
    {
        var open = db.Set<DecisionTaskRow>().AsNoTracking().Where(t => t.State == DecisionTaskState.Open);
        if (overdueOnly) open = open.Where(t => t.DueAt != null && t.DueAt < now);
        var total = await open.CountAsync(ct);
        var rows = await open.OrderBy(t => t.DueAt == null).ThenBy(t => t.DueAt).ThenBy(t => t.CreatedAt)
            .ThenBy(t => t.Id).Skip(skip).Take(take).ToListAsync(ct);
        return (rows, total);
    }

    private static WorkItemSnapshot Snapshot(DecisionTaskRow row, DecisionQuestion question)
    {
        var snapshot = Plain(row, question);
        return row.Approvers is { } rule && ApproverSupport.Available
            ? RecordApproverRules.WithRule(snapshot, rule)
            : snapshot;
    }

    private static WorkItemSnapshot Plain(DecisionTaskRow row, DecisionQuestion question) =>
        new(new WorkItemRef(Module, DecisionTasks.WorkItemType, row.Id),
            question.Titles.TryGetValue("en", out var title) ? title : question.Titles.Values.FirstOrDefault() ?? row.Id,
            row.State switch
            {
                DecisionTaskState.Answered => DecisionTasks.AnsweredState,
                DecisionTaskState.Cancelled => DecisionTasks.CancelledState,
                _ => DecisionTasks.OpenState
            },
            row.Assignee.ToWorkItemAssignee(), row.DueAt, row.AssigneeUnitId)
        {
            Sequence = row.Version
        };
}
