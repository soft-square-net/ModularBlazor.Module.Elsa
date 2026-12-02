using System.Net;
using System.Text.Json;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>
/// One thing Content's publish checks said when they stopped a publish or schedule: a copy of Content's
/// <c>PublishCheckProblem</c> (the <c>checks</c> of its 422), with only what a question shows.
/// </summary>
/// <param name="Level"><c>blocks</c>, <c>warning</c> or <c>missing</c> (a check that did not answer).</param>
public sealed record PublishCheckLine(string Module, string Check, string Level, string? Rule, string Message)
{
    public string? Fix { get; init; }

    public const string Blocks = "blocks";
    public const string Warning = "warning";
    public const string Missing = "missing";
}

/// <summary>What stopped a run's publish or schedule, and the version of the post it was about.</summary>
public sealed record StoppedByChecks(int Version, IReadOnlyList<PublishCheckLine> Lines)
{
    public string Serialize() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static StoppedByChecks? Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<StoppedByChecks>(json, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Content's refusal by the publish checks: <c>422</c> with a <c>checks</c> list.</summary>
public static class PublishChecks
{
    /// <summary>The permission that publishes despite the checks (Content's <c>ContentPermissions.PublishOverride</c>).</summary>
    public const string OverridePermission = "content.publish-override";

    /// <summary>Content's longest reason for an override.</summary>
    public const int MaxReason = 300;

    /// <summary>The most findings a question lists; the rest are counted.</summary>
    public const int MaxLines = 12;

    private const int MaxText = 300;

    /// <summary>
    /// The findings of a refusal by the publish checks, blocking ones and checks that did not answer first; null when the
    /// answer is anything else (another 422, such as DynamicFields' problems, is not the checks').
    /// </summary>
    public static IReadOnlyList<PublishCheckLine>? Of(PlatformAnswer answer)
    {
        if (answer.Status != HttpStatusCode.UnprocessableEntity) return null;
        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
                return null;
            var lines = new List<PublishCheckLine>();
            foreach (var item in checks.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                lines.Add(new PublishCheckLine(Text(item, "module") ?? "", Text(item, "check") ?? "",
                    Text(item, "level") ?? PublishCheckLine.Blocks, Text(item, "rule"), Text(item, "message") ?? "")
                {
                    Fix = Text(item, "fix")
                });
            }

            return lines.Count == 0
                ? null
                : [.. lines.OrderBy(l => l.Level == PublishCheckLine.Warning ? 1 : 0)];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? Clean(value.GetString())
            : null;

    /// <summary>Another module's text, as one line that cannot reorder the sentence it is shown in.</summary>
    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var clean = new string(text.Select(c => char.IsControl(c) ? ' ' : c).Where(c =>
            System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) is not
                (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)).ToArray()).Trim();
        if (clean.Length == 0) return null;
        return clean.Length > MaxText ? clean[..MaxText].TrimEnd() + "…" : clean;
    }
}
