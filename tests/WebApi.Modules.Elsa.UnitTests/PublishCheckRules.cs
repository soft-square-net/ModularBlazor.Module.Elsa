using System.Net;
using System.Text.Json;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>Reading Content's refusal by the publish checks, and the answers its question takes.</summary>
public class PublishCheckRules
{
    private static PlatformAnswer Answer(HttpStatusCode status, object body) =>
        new(status, JsonSerializer.Serialize(body, JsonSerializerOptions.Web));

    [Fact]
    public void A_422_with_checks_gives_the_findings_blocking_and_missing_first()
    {
        var lines = PublishChecks.Of(Answer(HttpStatusCode.UnprocessableEntity, new
        {
            title = "The publish checks stopped it.",
            checks = new object[]
            {
                new { module = "seo", check = "seo", level = "warning", rule = "title-length", message = "Long title." },
                new { module = "seo", check = "seo", level = "blocks", rule = "image-alt", message = "No alt‮ text.\n", fix = "Describe it." },
                new { module = "legal", check = "legal", level = "missing", message = "The check did not answer." }
            }
        }));

        lines.ShouldNotBeNull();
        lines.Select(l => l.Level).ShouldBe(["blocks", "missing", "warning"]);
        lines[0].ShouldBe(new PublishCheckLine("seo", "seo", "blocks", "image-alt", "No alt text.") { Fix = "Describe it." });
        lines[1].Rule.ShouldBeNull();
    }

    [Fact]
    public void Any_other_refusal_is_not_the_checks()
    {
        PublishChecks.Of(Answer(HttpStatusCode.UnprocessableEntity, new { problems = new[] { new { path = "title" } } })).ShouldBeNull();
        PublishChecks.Of(Answer(HttpStatusCode.BadRequest, new { checks = new[] { new { level = "blocks" } } })).ShouldBeNull();
        PublishChecks.Of(new PlatformAnswer(HttpStatusCode.UnprocessableEntity, "not json")).ShouldBeNull();
        PublishChecks.Of(Answer(HttpStatusCode.UnprocessableEntity, new { checks = Array.Empty<object>() })).ShouldBeNull();
    }

    [Theory]
    [InlineData("publish-anyway", true)]
    [InlineData("schedule-anyway", true)]
    [InlineData("return", false)]
    [InlineData("leave", false)]
    public void Only_the_anyway_choices_override(string choice, bool overrides)
    {
        DecisionKinds.Overrides(DecisionKinds.PublishChecks, choice).ShouldBe(overrides);
        DecisionKinds.Overrides(DecisionKinds.Publish, choice).ShouldBeFalse();
    }

    [Fact]
    public void An_override_needs_a_reason_and_a_schedule_a_time_to_come()
    {
        var now = DateTimeOffset.UtcNow;
        Check("publish-anyway", new { }).ShouldHaveSingleItem().Field.ShouldBe(DecisionKinds.Fields.OverrideReason);
        Check("publish-anyway", new { overrideReason = "  " }).ShouldHaveSingleItem().Code.ShouldBe("required");
        Check("publish-anyway", new { overrideReason = "Signed off." }).ShouldBeEmpty();
        Check("schedule-anyway", new { overrideReason = "Signed off.", publishAt = now.AddMinutes(-1) })
            .ShouldHaveSingleItem().Code.ShouldBe("too-small");
        Check("schedule-anyway", new { overrideReason = "Signed off.", publishAt = now.AddMinutes(5) }).ShouldBeEmpty();
        Check("leave", new { }).ShouldBeEmpty();

        IReadOnlyList<soft.square.net.WebApi.Contracts.Decisions.DecisionFieldError> Check(string choice, object fields) =>
            DecisionKinds.Check(DecisionKinds.PublishChecks, choice, Fields(fields), now);
    }

    [Fact]
    public void The_question_lists_at_most_a_dozen_findings_and_counts_the_rest()
    {
        var lines = Enumerable.Range(1, PublishChecks.MaxLines + 3)
            .Select(i => new PublishCheckLine("seo", "seo", "blocks", $"rule-{i}", $"Finding {i}.")).ToList();
        var question = DecisionKinds.Question(new RunAuthorization(DecisionKinds.PublishChecks, 7, "a", "run"), "A story", null, lines);

        var message = question.Messages!["en"];
        message.ShouldContain($"rule-{PublishChecks.MaxLines}:");
        message.ShouldNotContain($"rule-{PublishChecks.MaxLines + 1}:");
        message.ShouldContain("and 3 more on the post's page.");
        question.Titles["en"].ShouldBe("The publish checks stopped post #7 \"A story\"");
    }

    private static Dictionary<string, JsonElement> Fields(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
}
