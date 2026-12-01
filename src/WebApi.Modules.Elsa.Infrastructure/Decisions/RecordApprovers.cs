using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.WorkItems;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// Whether the platform this module runs on knows a record's approvers (platform 1.0.0-preview.14). The host does not
/// check which platform a module was built for, so the module asks, and on an older one refuses the choice.
/// <para>
/// An older platform has none of the types: whatever names one of them is in a method of its own that is never inlined,
/// and is called only after asking here. Everything else in the module has to work without them.
/// </para>
/// </summary>
internal static class ApproverSupport
{
    private const string RuleType = "soft.square.net.WebApi.Contracts.Decisions.ApproverRule";

    public const string OldPlatform =
        "'Approvers of this record' needs a newer platform than this server's (1.0.0-preview.14 or later). " +
        "Update the platform, or ask a user or a role on a shift.";

    public static bool Available { get; } = IsIn(typeof(DecisionAssignee).Assembly);

    /// <summary>By name, so that asking needs nothing an older platform lacks.</summary>
    internal static bool IsIn(Assembly contracts) => contracts.GetType(RuleType) is not null;
}

/// <summary>
/// The platform's rule for a record's approvers, kept on a task as JSON. Only for a platform that has it
/// (<see cref="ApproverSupport"/>): each method is behind a call that is never inlined.
/// </summary>
internal static class RecordApproverRules
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static DecisionAssignee Assignee(string rule) => DecisionAssignee.RecordApprovers(Read(rule));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static WorkItemSnapshot WithRule(WorkItemSnapshot snapshot, string rule) =>
        snapshot with { Approvers = Read(rule) };

    /// <summary>
    /// Whether the user may answer now: they hold the permission in one of the rule's scopes (never through a grant for
    /// the whole tenant), and neither they nor the real person acting as them is excluded.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<bool> MayAnswerAsync(string rule, string userId, string? actorId, IGrantStore grants,
        DateTimeOffset now, CancellationToken ct) =>
        await DecisionAccess.MayAnswerActingAsync(Assignee(rule), userId, actorId, grants, now, ct);

    /// <summary>
    /// What the run's journal says when the question is asked, with no names: who is told first, or that nobody can
    /// approve yet.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<string> ToldAsync(string rule, IGrantStore grants, DateTimeOffset now, CancellationToken ct)
    {
        var read = Read(rule);
        var holders = await grants.ListHoldersAsync(read.Permission, read.AllScopes(), ct);
        var told = ApproverAccess.Alerted(read, holders, now);
        if (told.Count == 0) return "No one can approve this yet; the question waits.";
        if (told is [var one] && one == read.Named) return "The named approver is told first.";
        for (var i = 0; i < read.Levels.Count; i++)
            if (holders.Any(g => told.Contains(g.UserId) &&
                                 read.Levels[i].Contains(g.Scope, StringComparer.OrdinalIgnoreCase)))
                return $"{told.Count} approver(s) are told first, from level {i + 1} of {read.Levels.Count}.";
        return $"{told.Count} approver(s) are told first.";
    }

    /// <summary>Whether nobody may approve now: there is nobody to tell.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static async Task<bool> NobodyAsync(string rule, IGrantStore grants, DateTimeOffset now, CancellationToken ct)
    {
        var read = Read(rule);
        var holders = await grants.ListHoldersAsync(read.Permission, read.AllScopes(), ct);
        return ApproverAccess.Alerted(read, holders, now).Count == 0;
    }

    private static ApproverRule Read(string rule) =>
        JsonSerializer.Deserialize<ApproverRule>(rule, JsonSerializerOptions.Web)
        ?? throw new InvalidOperationException("A task for a record's approvers has no rule.");
}
