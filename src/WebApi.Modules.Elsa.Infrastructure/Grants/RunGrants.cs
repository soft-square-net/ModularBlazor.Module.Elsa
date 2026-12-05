using System.Globalization;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Medallion.Threading;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>
/// Keeps the grants of a run's "Grant permission" steps as they should be now. It works out all of them from the
/// modules' current state and replaces the run's source with them, so that an event that comes late, twice or never does
/// no harm: the next one, or the sweep, puts it right. Every grant ends with its holder's shift by the clock as well.
/// <list type="bullet">
/// <item>Whom: the user the step names, else who has the step's work now.</item>
/// <item>Where: the one content of a content's run; a post's run gives the post and each of its contents.</item>
/// <item>How long: until the end of the shift the holder is first seen checked in to, in the work's unit. Without one
/// nothing is granted until they check in; after it, nothing more is granted to them.</item>
/// <item>A run that is finished, cancelled or failed holds nothing.</item>
/// </list>
/// Lives in the engine's container, used through <see cref="IElsaRunner"/>, so the tenant is set.
/// </summary>
internal sealed class RunGrants(
    IRunGrantHost host,
    IRunBindings bindings,
    ContentModuleApi content,
    ShiftsModuleApi shifts,
    IWorkflowInstanceStore instances,
    IDistributedLockProvider locks,
    ITenantAccessor tenant,
    GrantPolicy policy,
    TimeProvider clock,
    ILogger<RunGrants> logger)
{
    /// <summary>The source of a run's grants: writing it replaces whatever the run held.</summary>
    public static string Source(string instanceId) => "workflow:" + instanceId;

    /// <summary>How long a step's run may be unknown to the engine before it counts as gone (it may not be saved yet).</summary>
    private static readonly TimeSpan Unsaved = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan LockTimeout = TimeSpan.FromMinutes(2);

    private string TenantId => tenant.TenantId!;

    /// <param name="running">The run asks itself, while it runs: what the engine has stored of it is not looked at.</param>
    /// <returns>How many grants the run holds now.</returns>
    public async Task<int> ReconcileAsync(string instanceId, CancellationToken ct, bool running = false)
    {
        await using var handle = await locks.AcquireLockAsync($"run-grants:{TenantId}:{instanceId}", LockTimeout, ct);
        var rows = await host.InStoreAsync(TenantId, (store, token) => store.OfRunAsync(instanceId, token), ct);
        if (rows.Count == 0) return 0;

        if (!running)
        {
            var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = instanceId }, ct);
            // Failed first: it counts as finished too, but may be run again, so its steps are kept.
            if (instance?.SubStatus == WorkflowSubStatus.Faulted) return await HoldNothingAsync(instanceId, ct);
            if (instance?.Status == WorkflowStatus.Finished ||
                (instance is null && clock.GetUtcNow() - rows.Max(r => r.CreatedAt) > Unsaved))
            {
                await HoldNothingAsync(instanceId, ct);
                await host.InStoreAsync(TenantId, async (store, token) =>
                {
                    await store.DeleteRunAsync(instanceId, token);
                    return true;
                }, ct);
                return 0;
            }

            if (instance is null) return 0;
        }

        if (await bindings.FindAsync(TenantId, instanceId, ct) is not { } binding)
            return await HoldNothingAsync(instanceId, ct);
        var post = await content.PostAsync(binding.PostId, ct)
            ?? throw new PlatformUnavailableException($"Content does not serve post {binding.PostId}.");
        // A post that left the run's press, or that another run has now, is no longer this run's to give rights on.
        if (!string.Equals(post.PressId, binding.PressId, StringComparison.Ordinal) ||
            (post.RunId is not null && !string.Equals(post.RunId, binding.RootInstanceId, StringComparison.Ordinal)))
            return await HoldNothingAsync(instanceId, ct);

        string? assignee;
        Guid unit;
        List<string> scopes;
        if (binding.ContentId is { } contentId)
        {
            var work = await content.ContentAsync(contentId, ct)
                ?? throw new PlatformUnavailableException($"Content does not serve content {contentId}.");
            var attached = (post.Contents ?? []).Any(c => c.ContentId == contentId && !c.Archived);
            assignee = work.AssigneeId;
            unit = work.UnitId ?? binding.SectionId;
            scopes = attached && work.ArchivedAt is null ? [ContentScope(contentId)] : [];
        }
        else
        {
            assignee = post.AssigneeId;
            unit = post.UnitId ?? binding.SectionId;
            scopes =
            [
                AccessScope.Of("post", post.Id.ToString(CultureInfo.InvariantCulture)),
                .. (post.Contents ?? []).Where(c => !c.Archived).Select(c => ContentScope(c.ContentId))
            ];
        }

        var onShift = await shifts.RunningAsync(unit, ct);
        var catalog = await host.CatalogAsync(TenantId, ct);
        var now = clock.GetUtcNow();
        var wanted = new List<NewGrant>();
        foreach (var row in rows)
        {
            var holder = Text(row.UserId) ?? Text(assignee);
            if (row.HolderId != holder)
            {
                row.HolderId = holder;
                row.ShiftId = null;
            }

            row.UnitId = unit;
            if (holder is null) continue;

            var theirs = onShift
                .Where(s => s.EndsAt > now && s.Rota.Any(m =>
                    m.UserId == holder && m is { CheckedInAt: not null, CheckedOutAt: null }))
                .OrderByDescending(s => s.EndsAt).ToList();
            row.ShiftId ??= theirs.Count > 0 ? theirs[0].Id : null;
            if (theirs.FirstOrDefault(s => s.Id == row.ShiftId) is not { } shift) continue;
            if (policy.Refusal(row.Permission, catalog) is { } refused)
            {
                logger.LogWarning("Workflow instance {InstanceId} grants nothing for one step: {Reason}", instanceId, refused);
                continue;
            }

            wanted.AddRange(scopes.Select(scope => new NewGrant(holder, row.Permission, scope, ValidTo: shift.EndsAt)));
        }

        await ReplaceAsync(instanceId, [.. wanted.Distinct()], ct);
        // After the grants: a crash in between only works them out again.
        await host.InStoreAsync(TenantId, async (store, token) =>
        {
            await store.SaveHoldersAsync([.. rows], token);
            return true;
        }, ct);
        return wanted.Distinct().Count();
    }

    /// <summary>Brings up to date the runs whose steps are about any of the subjects (<see cref="Subjects"/>).</summary>
    public async Task OnSubjectsAsync(IReadOnlyCollection<string> subjects, CancellationToken ct)
    {
        if (subjects.Count == 0) return;
        var rows = await host.InStoreAsync(TenantId, (store, token) => store.AllAsync(token), ct);
        var touched = rows.Where(r => SubjectsOf(r).Any(subjects.Contains)).Select(r => r.InstanceId).Distinct().ToList();
        // A failure here reaches the event's inbox, which delivers it again.
        foreach (var instanceId in touched) await ReconcileAsync(instanceId, ct);
    }

    /// <summary>The current tenant's runs with grant steps. One that fails does not stop the others.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var rows = await host.InStoreAsync(TenantId, (store, token) => store.AllAsync(token), ct);
        foreach (var instanceId in rows.Select(r => r.InstanceId).Distinct().ToList())
        {
            try
            {
                await ReconcileAsync(instanceId, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "The grants of workflow instance {InstanceId} could not be brought up to date.",
                    instanceId);
            }
        }
    }

    private static IEnumerable<string> SubjectsOf(RunGrantRow row)
    {
        yield return Subjects.Post(row.PostId);
        yield return Subjects.Project(row.ProjectId);
        if (row.ContentId is { } contentId) yield return Subjects.Content(contentId);
        if (row.UnitId is { } unit) yield return Subjects.Unit(unit);
    }

    private static string ContentScope(Guid contentId) => AccessScope.Of("content", contentId.ToString("D"));

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<int> HoldNothingAsync(string instanceId, CancellationToken ct)
    {
        await ReplaceAsync(instanceId, [], ct);
        return 0;
    }

    // Only when something differs: every write drops the users' cached rights everywhere.
    private Task<bool> ReplaceAsync(string instanceId, IReadOnlyCollection<NewGrant> wanted, CancellationToken ct) =>
        host.InGrantsAsync(TenantId, async (grants, token) =>
        {
            var source = Source(instanceId);
            var held = await grants.ListAsync(null, source, token);
            if (held.Select(g => Key(g.UserId, g.Permission, g.Scope, g.ValidTo)).Order(StringComparer.Ordinal)
                .SequenceEqual(wanted.Select(g => Key(g.UserId, g.Permission, g.Scope, g.ValidTo)).Order(StringComparer.Ordinal)))
                return false;
            await grants.ReplaceSourceAsync(source, wanted, token);
            return true;
        }, ct);

    // To the second: a database keeps fewer digits of a time than .NET does.
    private static string Key(string user, string permission, string scope, DateTimeOffset? until) =>
        string.Join('\n', user, permission, scope, until?.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
}
