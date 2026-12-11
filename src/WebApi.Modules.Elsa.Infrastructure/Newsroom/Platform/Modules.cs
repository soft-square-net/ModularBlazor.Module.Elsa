using System.Net;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

// What the activities read from and ask of the other modules: only the fields they use, copied from each module's API
// (consumers copy records, so no type is shared across the modules' load contexts). Every route goes through the gateway.

public sealed record PostSnapshot(
    int Id, int Version, string State, IReadOnlyList<string> Categories, Guid? UnitId, DateTimeOffset? ScheduledFor,
    string? OwnerId = null, IReadOnlyList<PostContentSnapshot>? Contents = null, string? PostKind = null,
    IReadOnlyList<PostHistoryEntry>? History = null, string? PressId = null, string? Title = null, string? RunId = null,
    DateTimeOffset? PublishedAt = null, string? AssigneeId = null)
{
    /// <summary>
    /// Whether the post's schedule was taken back since a reviewer last approved it. Content shows such a post as plain
    /// "Approved", but publishing it is the desk's to decide again: a workflow must neither publish nor schedule it.
    /// Read from the post's history (oldest first), so that it also holds for what happened while nothing was looking.
    /// </summary>
    public bool ScheduleTakenBack =>
        History?.LastOrDefault(e => e.Action is "approved" or "unscheduled")?.Action == "unscheduled";
}

/// <summary>One entry of a post's history.</summary>
public sealed record PostHistoryEntry(string Action);

/// <summary>A content attached to a post. <paramref name="FieldKey"/> is its content kind.</summary>
public sealed record PostContentSnapshot(
    Guid ContentId, bool Required, string FieldKey, string Stage, bool Archived, int? AcceptedRevision = null);

public sealed record ContentSnapshot(
    Guid Id, int Version, string Stage, string? AssigneeId, string? SectionId, Guid? UnitId, string? FieldKey = null,
    int? AcceptedRevision = null, DateTimeOffset? ArchivedAt = null, ContentLockSnapshot? Lock = null);

/// <summary>Who works on a content for a run, and until when.</summary>
public sealed record ContentLockSnapshot(string HolderId, string RunId, DateTimeOffset ExpiresAt);

/// <summary>The person whose decision a command carries out, and the task they answered.</summary>
public sealed record CommandDecision(string UserId, string TaskId);

/// <summary>
/// One of Content's workflow commands (<c>POST /api/content/posts/{id}/workflow/commands</c>), a copy of Content's
/// record. The run and press are filled in from the run's binding when it is sent.
/// </summary>
public sealed record WorkflowCommandBody(string CommandId, string Type, int ExpectedVersion)
{
    public string RunId { get; init; } = "";
    public string PressId { get; init; } = "";
    public Guid? ContentId { get; init; }
    public CommandDecision? Decision { get; init; }
    public Guid? ProjectId { get; init; }
    public string? State { get; init; }
    public string? AssigneeId { get; init; }
    public Guid? UnitId { get; init; }
    public DateTimeOffset? PublishAt { get; init; }
    public DateTimeOffset? DueAt { get; init; }
    public string? Reason { get; init; }

    /// <summary>
    /// Publish or schedule despite what Content's publish checks found, for this reason (at most 300 characters). Only
    /// with a person's decision; Content checks that they hold <c>content.publish-override</c> and keeps the reason in
    /// the post's history.
    /// </summary>
    public string? OverrideReason { get; init; }
}

public sealed record RotaMember(
    string UserId, string RoleKey, bool IsLead, DateTimeOffset? CheckedInAt, DateTimeOffset? CheckedOutAt);

public sealed record ShiftSnapshot(
    int Id, Guid? UnitId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool Published, bool Running, bool Ended,
    IReadOnlyList<RotaMember> Rota);

public sealed record UnitSnapshot(Guid Id, Guid? ParentId, string Path, IReadOnlyList<string> Tags, IReadOnlyList<string> Categories);

public sealed record UnitMember(string Subject, string? PositionKey);

/// <summary>Content's public API (/api/content).</summary>
internal sealed class ContentModuleApi(PlatformApi api)
{
    public Task<PostSnapshot?> PostAsync(int id, CancellationToken ct) => api.FindAsync<PostSnapshot>($"/api/content/posts/{id}", ct);

    /// <summary>A category of <c>GET /api/content/categories</c>: its id and the Taxonomies term it points to, if any.</summary>
    private sealed record CategoryTerm(string Id, int? TermId);

    /// <summary>
    /// The Taxonomies terms of these categories of the press, in their order. A category that is no term has none, and so
    /// has every category of a Content from before terms (it sends no <c>termId</c>).
    /// </summary>
    public async Task<IReadOnlyList<int>> TermIdsAsync(string? pressId, IReadOnlyCollection<string> categoryIds, CancellationToken ct)
    {
        if (categoryIds.Count == 0) return [];
        var path = "/api/content/categories" + (string.IsNullOrEmpty(pressId) ? "" : $"?pressId={Uri.EscapeDataString(pressId)}");
        var terms = (await api.FindAsync<List<CategoryTerm>>(path, ct) ?? [])
            .Where(c => c.TermId is not null)
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().TermId!.Value, StringComparer.Ordinal);
        return [.. categoryIds.Where(terms.ContainsKey).Select(id => terms[id]).Distinct()];
    }

    /// <summary>
    /// Whether a Section with these categories serves the post (<see cref="UnitCategories"/>): one of them names one of the
    /// post's categories by id or by the term it points to, or is "*". The terms are looked up only when matching by id
    /// fails and the Section names a term at all.
    /// </summary>
    public async Task<bool> SectionServesAsync(IReadOnlyCollection<string> served, PostSnapshot post, CancellationToken ct)
    {
        if (UnitCategories.Covers(served, post.Categories)) return true;
        if (!UnitCategories.NamesTerms(served)) return false;
        return UnitCategories.Covers(served, UnitCategories.KeysOf([], await TermIdsAsync(post.PressId, post.Categories, ct)));
    }

    public Task<ContentSnapshot?> ContentAsync(Guid id, CancellationToken ct) =>
        api.FindAsync<ContentSnapshot>($"/api/content/contents/{id:D}", ct);

    /// <summary>A workflow command of the post's run. A 403 is Content's answer about the command.</summary>
    public Task<PlatformAnswer> CommandAsync(int postId, WorkflowCommandBody command, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{postId}/workflow/commands", command, ct, refusalIsAnswer: true);

    private sealed record ProcessingTime(int Minutes);

    /// <summary>The section's processing time on the press, else the press's, else Content's default.</summary>
    public async Task<int> ProcessingMinutesAsync(string pressId, Guid? unitId, CancellationToken ct)
    {
        var path = $"/api/content/processing-times/resolve?pressId={Uri.EscapeDataString(pressId)}" +
                   (unitId is { } unit ? $"&unitId={unit:D}" : "");
        return (await api.FindAsync<ProcessingTime>(path, ct)
                ?? throw new PlatformUnavailableException($"Content resolved no processing time for press '{pressId}'.")).Minutes;
    }

    /// <param name="unitId">Null clears the unit.</param>
    public Task<PlatformAnswer> SetPostUnitAsync(int id, int version, Guid? unitId, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Put, $"/api/content/posts/{id}/unit", new { version, unitId }, ct);

    public Task<PlatformAnswer> AssignAsync(ContentSnapshot content, string assigneeId, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/contents/{content.Id:D}/assign",
            new { version = content.Version, sectionId = content.SectionId, assigneeId }, ct);

    public Task<PlatformAnswer> SetContentUnitAsync(Guid id, int version, Guid unitId, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Put, $"/api/content/contents/{id:D}/unit", new { version, unitId }, ct);

    public Task<PlatformAnswer> AcceptAsync(int id, int version, string shiftId, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{id}/accept", new { version, shiftId }, ct);

    public Task<PlatformAnswer> AssignPostAsync(int id, int version, string assigneeId, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{id}/assign", new { version, assigneeId }, ct);

    public Task<PlatformAnswer> PublishAsync(int id, int version, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{id}/publish", new { version }, ct);

    public Task<PlatformAnswer> ScheduleAsync(int id, int version, DateTimeOffset publishAt, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{id}/schedule", new { version, publishAt }, ct);

    /// <summary>A scheduled post becomes approved again, with no schedule.</summary>
    public Task<PlatformAnswer> UnscheduleAsync(int id, int version, CancellationToken ct) =>
        api.SendAsync(HttpMethod.Post, $"/api/content/posts/{id}/unschedule", new { version }, ct);
}

/// <summary>Shifts' public API (/api/shifts).</summary>
internal sealed class ShiftsModuleApi(PlatformApi api, TimeProvider clock)
{
    /// <summary>The unit's shifts that run now.</summary>
    public async Task<IReadOnlyList<ShiftSnapshot>> RunningAsync(Guid unitId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var from = Uri.EscapeDataString(now.AddDays(-2).ToString("O"));
        var to = Uri.EscapeDataString(now.AddDays(1).ToString("O"));
        var shifts = await api.FindAsync<List<ShiftSnapshot>>($"/api/shifts/shifts?from={from}&to={to}", ct) ?? [];
        return shifts.Where(s => s.UnitId == unitId && s.Published && s.Running && !s.Ended).ToArray();
    }

    /// <summary>One shift, or null when Shifts does not know it.</summary>
    public Task<ShiftSnapshot?> ShiftAsync(int shiftId, CancellationToken ct) =>
        api.FindAsync<ShiftSnapshot>($"/api/shifts/shifts/{shiftId}", ct);

    /// <summary>Whether that shift is over: checked out as a whole, ended by the clock, or gone.</summary>
    public async Task<bool> HasEndedAsync(int shiftId, CancellationToken ct) =>
        await api.FindAsync<ShiftSnapshot>($"/api/shifts/shifts/{shiftId}", ct) is not { Ended: false };
}

/// <summary>Organization's directory of the tenant's units (/api/organization/local).</summary>
internal sealed class OrganizationModuleApi(PlatformApi api)
{
    public async Task<IReadOnlyList<UnitSnapshot>> UnitsAsync(CancellationToken ct) =>
        await api.FindAsync<List<UnitSnapshot>>("/api/organization/local/units", ct)
        ?? throw new PlatformUnavailableException("Organization's unit directory is not served.");

    public Task<UnitSnapshot?> UnitAsync(Guid id, CancellationToken ct) =>
        api.FindAsync<UnitSnapshot>($"/api/organization/local/units/{id:D}", ct);

    /// <summary>The post categories the unit serves ("*" is all of them); null when the unit is unknown.</summary>
    public async Task<IReadOnlyList<string>?> CategoriesAsync(Guid unitId, CancellationToken ct) =>
        await api.FindAsync<List<string>>($"/api/organization/local/units/{unitId:D}/categories", ct);

    public async Task<IReadOnlyList<UnitMember>> MembersAsync(Guid unitId, CancellationToken ct) =>
        await api.FindAsync<List<UnitMember>>($"/api/organization/local/units/{unitId:D}/members", ct) ?? [];
}
