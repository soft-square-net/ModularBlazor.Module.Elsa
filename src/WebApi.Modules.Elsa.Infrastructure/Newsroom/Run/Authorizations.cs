using System.Text.Json;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>
/// What an authorizing question lets the workflow do, fixed by the engine when it asked: which kind of step, on which
/// post of which run and press, and for whom. Stored with the task, never changed, and the only source of the command
/// that follows the answer. Nothing in it comes from an activity's input.
/// </summary>
public sealed record RunAuthorization(string Kind, int PostId, string PressId, string RunId)
{
    /// <summary>The post's version when the question was asked.</summary>
    public int AskedVersion { get; init; }

    /// <summary>Hand over: the reviewer it would give the review to.</summary>
    public string? NewReviewer { get; init; }

    /// <summary>Take down: the publication it is about. A later publication is not this run's to take down.</summary>
    public DateTimeOffset? Publication { get; init; }

    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static RunAuthorization Read(string json) =>
        JsonSerializer.Deserialize<RunAuthorization>(json, JsonSerializerOptions.Web)
        ?? throw new InvalidOperationException("The task's authorization is empty.");
}
