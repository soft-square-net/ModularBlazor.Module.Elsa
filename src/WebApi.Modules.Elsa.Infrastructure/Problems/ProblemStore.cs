using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Contracts.WorkItems;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <summary>A problem as it was just seen.</summary>
public sealed record ProblemSeen(string Key, string Kind, string Reason, string Module, string Record)
{
    public string? DefinitionId { get; init; }
    public string? InstanceId { get; init; }
    public string? Occurrence { get; init; }
}

/// <summary>
/// The tenant's workflow problems, their contacts and each contact's work item. An item changes in the same save as the
/// row that says so (the outbox), so "My work" never misses one.
/// </summary>
public sealed class ProblemStore(WorkflowEventsDbContext db, IIntegrationEvents events, TimeProvider clock)
{
    public const string WorkItemType = "workflow-problem";
    public const string OpenItem = "open";
    public const string ClosedItem = "closed";

    public static string WaitKey(string instanceId, string activityInstanceId) => $"wait:{instanceId}:{activityInstanceId}";
    public static string NobodyKey(string taskId) => $"nobody:{taskId}";
    public static string FailedKey(string instanceId) => $"failed:{instanceId}";

    public static string StartKey(string record, string occurrence) => "start:" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{record.Length}:{record}{occurrence}")));

    public Task<WorkflowProblemRow?> OpenOfKeyAsync(string key, CancellationToken ct) =>
        db.Set<WorkflowProblemRow>().FirstOrDefaultAsync(p => p.Key == key && p.ClosedAt == null, ct);

    /// <summary>
    /// Notes that a problem is there. A new one is only watched unless <paramref name="atOnce"/>; one that is open keeps
    /// the time it was first seen. A run that failed has its problem once: after someone marked it handled, it is not
    /// made again.
    /// </summary>
    public async Task ObserveAsync(ProblemSeen seen, bool atOnce, CancellationToken ct, string? workflowName = null)
    {
        var now = clock.GetUtcNow();
        var row = await OpenOfKeyAsync(seen.Key, ct);
        if (row is null)
        {
            if (seen.Kind == ProblemKinds.Failed &&
                await db.Set<WorkflowProblemRow>().AnyAsync(p => p.Key == seen.Key, ct))
                return;
            db.Add(new WorkflowProblemRow
            {
                Id = Guid.NewGuid().ToString("N"), Key = seen.Key, Kind = seen.Kind, Reason = seen.Reason,
                Module = seen.Module, Record = seen.Record, DefinitionId = seen.DefinitionId, WorkflowName = workflowName,
                InstanceId = seen.InstanceId, Occurrence = seen.Occurrence, Since = now,
                RaisedAt = atOnce ? now : null, Version = 1
            });
        }
        else
        {
            if (row.Reason == seen.Reason && (!atOnce || row.RaisedAt is not null) &&
                (workflowName is null || row.WorkflowName == workflowName))
                return;
            row.Reason = seen.Reason;
            row.WorkflowName = workflowName ?? row.WorkflowName;
            row.DefinitionId = seen.DefinitionId ?? row.DefinitionId;
            if (atOnce) row.RaisedAt ??= now;
            row.Version++;
        }

        await SaveAsync(ct); // another replica saw it too: the next look finds its row
    }

    /// <summary>
    /// The problem of this key is over. One that was only watched leaves nothing behind; a raised one is kept as closed,
    /// and its work items close with it.
    /// </summary>
    public async Task CloseAsync(string key, CancellationToken ct)
    {
        if (await OpenOfKeyAsync(key, ct) is { } row) await CloseRowAsync(row, null, ct);
    }

    /// <summary>Closes what a run that is over no longer has. A failure stays.</summary>
    public async Task CloseRunAsync(string instanceId, CancellationToken ct)
    {
        var open = await db.Set<WorkflowProblemRow>()
            .Where(p => p.InstanceId == instanceId && p.ClosedAt == null && p.Kind != ProblemKinds.Failed)
            .ToListAsync(ct);
        foreach (var row in open) await CloseRowAsync(row, null, ct);
    }

    /// <summary>A person says they have seen to it. Only what cannot close by itself for certain: a failure or a start.</summary>
    public async Task<bool> MarkHandledAsync(string id, string userId, CancellationToken ct) =>
        await FindRaisedAsync(id, ct) is { ClosedAt: null } row && CanBeHandled(row) &&
        await CloseRowAsync(row, userId, ct);

    public static bool CanBeHandled(WorkflowProblemRow row) => row.Kind is ProblemKinds.Failed or ProblemKinds.Start;

    private async Task<bool> CloseRowAsync(WorkflowProblemRow row, string? handledBy, CancellationToken ct)
    {
        if (row.RaisedAt is null)
        {
            db.Remove(row);
        }
        else
        {
            row.ClosedAt = clock.GetUtcNow();
            row.HandledBy = handledBy;
            row.Version++;
            var alerts = await db.Set<ProblemAlertRow>()
                .Where(a => a.ProblemId == row.Id && a.State == ProblemAlertState.Open).ToListAsync(ct);
            foreach (var alert in alerts)
            {
                alert.State = ProblemAlertState.Closed;
                alert.Sequence++;
                events.PublishWorkItemStateChanged(Item(row, alert, ClosedItem), OpenItem);
            }
        }

        return await SaveAsync(ct);
    }

    /// <summary>Raises what has been watched for long enough.</summary>
    public async Task RaiseDueAsync(TimeSpan after, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var seenBefore = now - after;
        var due = await db.Set<WorkflowProblemRow>()
            .Where(p => p.ClosedAt == null && p.RaisedAt == null && p.Since <= seenBefore)
            .ToListAsync(ct);
        foreach (var row in due)
        {
            row.RaisedAt = now;
            row.Version++;
            await SaveAsync(ct);
        }
    }

    /// <summary>
    /// Brings the work items to what they should be: one for each contact of each open raised problem. A person who is no
    /// longer a contact loses theirs.
    /// </summary>
    public async Task AlertAsync(CancellationToken ct)
    {
        var contacts = (await ContactsAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var open = await db.Set<WorkflowProblemRow>().AsNoTracking()
            .Where(p => p.ClosedAt == null && p.RaisedAt != null).Select(p => p.Id).ToListAsync(ct);
        var alerted = await db.Set<ProblemAlertRow>().AsNoTracking()
            .Where(a => a.State == ProblemAlertState.Open).ToListAsync(ct);
        var wanted = open.SelectMany(id => contacts.Select(user => (id, user))).ToHashSet();
        var have = alerted.Select(a => (a.ProblemId, a.UserId)).ToHashSet();
        foreach (var (id, user) in wanted.Except(have)) await SetAlertAsync(id, user, ProblemAlertState.Open, ct);
        foreach (var (id, user) in have.Except(wanted)) await SetAlertAsync(id, user, ProblemAlertState.Removed, ct);
    }

    private async Task SetAlertAsync(string problemId, string userId, ProblemAlertState state, CancellationToken ct)
    {
        // Read again: it may have closed since the list was made.
        db.ChangeTracker.Clear();
        var problem = await db.Set<WorkflowProblemRow>().AsNoTracking().FirstOrDefaultAsync(p => p.Id == problemId, ct);
        if (problem is null || (state == ProblemAlertState.Open && problem.ClosedAt is not null)) return;
        var alert = await db.Set<ProblemAlertRow>()
            .FirstOrDefaultAsync(a => a.ProblemId == problemId && a.UserId == userId, ct);
        if (alert is null)
        {
            if (state != ProblemAlertState.Open) return;
            db.Add(alert = new ProblemAlertRow { ProblemId = problemId, UserId = userId, CreatedAt = clock.GetUtcNow() });
        }
        else if (alert.State == state)
        {
            return;
        }

        alert.State = state;
        alert.Sequence++;
        if (state == ProblemAlertState.Open)
            events.PublishWorkItemAssigned(Item(problem, alert, OpenItem), null);
        else
            events.PublishWorkItemRemoved(new WorkItemRemoved(Ref(alert)) { Reason = "unassigned", Sequence = alert.Sequence });
        await SaveAsync(ct);
    }

    private static WorkItemRef Ref(ProblemAlertRow alert) =>
        new(Decisions.DecisionStore.Module, WorkItemType, $"{alert.ProblemId}~{alert.UserId}");

    private static WorkItemSnapshot Item(WorkflowProblemRow problem, ProblemAlertRow alert, string state) =>
        new(Ref(alert), $"Workflow problem: {problem.Record}", state, WorkItemAssignee.User(alert.UserId), null, null)
        {
            Titles = new Dictionary<string, string>
            {
                ["en"] = $"Workflow problem: {problem.Record}",
                ["ar"] = $"مشكلة في سير العمل: {problem.Record}"
            },
            Sequence = alert.Sequence
        };

    /// <summary>The raised problems that are open, the oldest first.</summary>
    public async Task<IReadOnlyList<WorkflowProblemRow>> ListOpenAsync(int take, CancellationToken ct) =>
        await db.Set<WorkflowProblemRow>().AsNoTracking()
            .Where(p => p.ClosedAt == null && p.RaisedAt != null)
            .OrderBy(p => p.Since).ThenBy(p => p.Id)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>A problem someone may be shown: a raised one, open or closed.</summary>
    public Task<WorkflowProblemRow?> FindRaisedAsync(string id, CancellationToken ct) =>
        db.Set<WorkflowProblemRow>().FirstOrDefaultAsync(p => p.Id == id && p.RaisedAt != null, ct);

    public async Task<IReadOnlyList<WorkflowProblemRow>> OpenOfAsync(string kind, string module, string record,
        CancellationToken ct) =>
        await db.Set<WorkflowProblemRow>().AsNoTracking()
            .Where(p => p.ClosedAt == null && p.Kind == kind && p.Module == module && p.Record == record)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<WorkflowProblemRow>> OpenOfKindAsync(string kind, CancellationToken ct) =>
        await db.Set<WorkflowProblemRow>().AsNoTracking()
            .Where(p => p.ClosedAt == null && p.Kind == kind).ToListAsync(ct);

    public async Task<IReadOnlyList<string>> ContactsAsync(CancellationToken ct) =>
        await db.Set<ProblemContactRow>().AsNoTracking().OrderBy(c => c.AddedAt).ThenBy(c => c.UserId)
            .Select(c => c.UserId).ToListAsync(ct);

    public Task<bool> IsContactAsync(string userId, CancellationToken ct) =>
        db.Set<ProblemContactRow>().AnyAsync(c => c.UserId == userId, ct);

    /// <summary>Names exactly these people, and gives and takes back their items.</summary>
    public async Task SetContactsAsync(IReadOnlyCollection<string> userIds, string by, CancellationToken ct)
    {
        var stored = await db.Set<ProblemContactRow>().ToListAsync(ct);
        db.RemoveRange(stored.Where(c => !userIds.Contains(c.UserId, StringComparer.Ordinal)));
        var now = clock.GetUtcNow();
        foreach (var user in userIds.Where(u => stored.All(c => c.UserId != u)))
            db.Add(new ProblemContactRow { UserId = user, AddedBy = by, AddedAt = now });
        await db.SaveChangesAsync(ct);
        await AlertAsync(ct);
    }

    private async Task<bool> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // changed by another replica first; what was staged, events included, is dropped
            return false;
        }
    }
}

/// <summary>The store as the engine's container reaches it.</summary>
public interface IProblemBoard
{
    Task InStoreAsync(string tenantId, Func<ProblemStore, CancellationToken, Task> work, CancellationToken ct);
}

internal sealed class HostProblemBoard(IServiceProvider module) : IProblemBoard
{
    public async Task InStoreAsync(string tenantId, Func<ProblemStore, CancellationToken, Task> work, CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        await work(scope.ServiceProvider.GetRequiredService<ProblemStore>(), ct);
    }
}
