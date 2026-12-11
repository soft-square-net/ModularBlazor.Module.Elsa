namespace soft.square.net.Module.Elsa;

/// <summary>One post's run, as <c>GET api/elsa/runs</c> says it.</summary>
public sealed record RunItem(
    string RunId, Guid ProjectId, int PostId, string PressId, Guid SectionId, string DefinitionId, string Status,
    string? State, DateTimeOffset StartedAt, DateTimeOffset? EndsAt);

public sealed record RunPage(IReadOnlyList<RunItem> Items, int Total, bool Truncated, bool StatesKnown);

/// <summary>A workflow, as <c>GET api/elsa/definitions</c> says it.</summary>
public sealed record DefinitionItem(
    string DefinitionId, string Name, string Press, int Version, bool Published, bool Shipped, DateTimeOffset CreatedAt,
    bool CanDesign);

public sealed record DefinitionPage(IReadOnlyList<DefinitionItem> Items, bool StudioServed);

public sealed record ProviderItem(string Domain, string Module, string Version);

public sealed record ProviderPage(IReadOnlyList<ProviderItem> Items, IReadOnlyList<string> Problems);

/// <summary>An open decision task, as <c>GET api/elsa/decisions</c> says it: whom it waits for by kind only.</summary>
public sealed record DecisionItem(
    string Id, string RunId, string DefinitionId, IReadOnlyDictionary<string, string> Titles, string WaitsFor,
    DateTimeOffset CreatedAt, DateTimeOffset? DueAt, bool Overdue);

public sealed record DecisionPage(IReadOnlyList<DecisionItem> Items, int Total);

/// <summary>A shift of Shifts' <c>GET api/shifts/shifts</c>: only what the run filter shows.</summary>
public sealed record ShiftItem(int Id, Guid? UnitId, DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool Published, bool Running, bool Ended);

/// <summary>The words for the codes of the admin lists. Each result is a key of the module's texts.</summary>
public static class RunTexts
{
    public static readonly IReadOnlyList<string> States =
        ["Approved", "NeedsModeration", "InProduction", "ReadyForDesk", "Scheduled", "Published", "Killed"];

    public static readonly IReadOnlyList<string> Statuses = ["running", "waiting", "completed", "cancelled", "faulted"];

    public static string State(string? state) => state switch
    {
        "Approved" => "Approved",
        "NeedsModeration" => "Needs moderation",
        "InProduction" => "In production",
        "ReadyForDesk" => "Ready for the desk",
        "Scheduled" => "Scheduled",
        "Published" => "Published",
        "Killed" => "Killed",
        _ => "not known"
    };

    public static string WaitsFor(string kind) => kind switch
    {
        "user" => "A person",
        "unit" => "A unit",
        "permission" => "Anyone with a right",
        "approvers" => "The record's approvers",
        _ => "Nobody can answer it now"
    };

    public static string Title(IReadOnlyDictionary<string, string> titles, string culture) =>
        titles.TryGetValue(culture, out var own) ? own
        : titles.TryGetValue("en", out var english) ? english
        : titles.Values.FirstOrDefault() ?? "";

    public static string Status(string status) => status switch
    {
        "running" => "Running",
        "waiting" => "Waiting",
        "completed" => "Completed",
        "cancelled" => "Cancelled",
        "faulted" => "Failed",
        _ => "not known"
    };
}
