using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

/// <param name="RunId">Only for those who may see the tenant's runs; empty for a contact.</param>
public sealed record ProblemView(
    string Id, string Kind, string Reason, string Module, string Record, string? Workflow, DateTimeOffset Since,
    DateTimeOffset? ClosedAt, bool CanMarkHandled, string? RunId);

/// <param name="CanNameContacts">The caller manages the tenant's workflows.</param>
/// <param name="ContactsNamed">False: problems are listed here, and nobody is alerted of them.</param>
public sealed record ProblemList(IReadOnlyList<ProblemView> Items, bool ContactsNamed, bool CanNameContacts);

public sealed record ProblemContacts(IReadOnlyList<string> UserIds);

/// <summary>What a problem route answers: a value, a refusal in words, or nothing there for this caller.</summary>
public sealed record ProblemResult<T>(int Status, T? Value = default, string? Error = null)
{
    public static ProblemResult<T> Ok(T value) => new(200, value);
    public static ProblemResult<T> NotFound() => new(404);
    public static ProblemResult<T> Refused(string error) => new(400, Error: error);
}

/// <summary>
/// The problems and their contacts for one caller.
/// <list type="bullet">
/// <item>Whoever manages workflows for the whole tenant (<c>workflow.run</c> in the tenant's scope, so they see every
/// run and its journal already) sees the problems and names the contacts.</item>
/// <item>A named contact sees the problems: that a workflow exists, the record's reference and why it is stuck. Nothing
/// of the record or of the run, and no right to either.</item>
/// <item>Everyone else is told there is nothing here.</item>
/// </list>
/// </summary>
internal sealed class ProblemService(ProblemStore store, IAccessScopes access)
{
    public const string ManagePermission = "workflow.run";
    public const int MaxContacts = 20;
    private const int Shown = 500;

    private async Task<bool> ManagesAsync(CancellationToken ct) =>
        (await access.ScopesAsync(ManagePermission, ct)).Contains(AccessScope.Tenant);

    /// <summary>Null when the caller may see nothing here; else whether they manage the tenant's workflows.</summary>
    private async Task<bool?> CallerAsync(CancellationToken ct)
    {
        if (access.UserId is not { Length: > 0 } user) return null;
        if (await ManagesAsync(ct)) return true;
        return await store.IsContactAsync(user, ct) ? false : null;
    }

    public async Task<ProblemResult<ProblemList>> ListAsync(CancellationToken ct)
    {
        if (await CallerAsync(ct) is not { } manages) return ProblemResult<ProblemList>.NotFound();
        var rows = await store.ListOpenAsync(Shown, ct);
        return ProblemResult<ProblemList>.Ok(new ProblemList(rows.Select(r => View(r, manages)).ToList(),
            (await store.ContactsAsync(ct)).Count > 0, manages));
    }

    public async Task<ProblemResult<ProblemView>> GetAsync(string id, CancellationToken ct)
    {
        if (await CallerAsync(ct) is not { } manages || await store.FindRaisedAsync(id, ct) is not { } row)
            return ProblemResult<ProblemView>.NotFound();
        return ProblemResult<ProblemView>.Ok(View(row, manages));
    }

    public async Task<ProblemResult<ProblemView>> MarkHandledAsync(string id, CancellationToken ct)
    {
        if (await CallerAsync(ct) is not { } manages || await store.FindRaisedAsync(id, ct) is not { } row)
            return ProblemResult<ProblemView>.NotFound();
        if (!ProblemStore.CanBeHandled(row))
            return ProblemResult<ProblemView>.Refused("This problem closes by itself when it is over.");
        await store.MarkHandledAsync(id, access.UserId!, ct);
        return await store.FindRaisedAsync(id, ct) is { } after
            ? ProblemResult<ProblemView>.Ok(View(after, manages))
            : ProblemResult<ProblemView>.NotFound();
    }

    public async Task<ProblemResult<ProblemContacts>> ContactsAsync(CancellationToken ct) =>
        access.UserId is { Length: > 0 } && await ManagesAsync(ct)
            ? ProblemResult<ProblemContacts>.Ok(new ProblemContacts(await store.ContactsAsync(ct)))
            : ProblemResult<ProblemContacts>.NotFound();

    /// <param name="members">The tenant's active members among the ids given; asked only about people newly named.</param>
    public async Task<ProblemResult<ProblemContacts>> SetContactsAsync(ProblemContacts? given,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyCollection<string>>> members, CancellationToken ct)
    {
        if (access.UserId is not { Length: > 0 } user || !await ManagesAsync(ct))
            return ProblemResult<ProblemContacts>.NotFound();
        if (given?.UserIds is not { } ids || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128))
            return ProblemResult<ProblemContacts>.Refused("Give the people's user ids.");
        var wanted = ids.Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count > MaxContacts)
            return ProblemResult<ProblemContacts>.Refused($"Name at most {MaxContacts} people.");
        var already = await store.ContactsAsync(ct);
        var added = wanted.Except(already, StringComparer.Ordinal).ToList();
        if (added.Count > 0)
        {
            var known = await members(added, ct);
            if (added.Any(id => !known.Contains(id)))
                return ProblemResult<ProblemContacts>.Refused("Only active members of this tenant can be named.");
        }

        await store.SetContactsAsync(wanted, user, ct);
        return ProblemResult<ProblemContacts>.Ok(new ProblemContacts(await store.ContactsAsync(ct)));
    }

    private static ProblemView View(WorkflowProblemRow row, bool manages) =>
        new(row.Id, row.Kind, row.Reason, row.Module, row.Record, row.WorkflowName, row.Since, row.ClosedAt,
            row.ClosedAt is null && ProblemStore.CanBeHandled(row), manages ? row.InstanceId : null);
}
