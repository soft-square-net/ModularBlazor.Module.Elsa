using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.Runtime.Messages;
using soft.square.net.WebApi.Contracts.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>The default post and content workflows, run from their shipped files against a Content that checks commands.</summary>
[Collection(EngineTests.Collection)]
public sealed class RunFlowRuns(PostgresServer server) : IAsyncLifetime
{
    private const string Writer = "author";
    private const string Producer = "wren";
    private const string Reviewer = "rosa";
    private const string Publisher = "pia";
    private const int PostId = 42;

    private static readonly Guid Section = Guid.Parse("7f1d2c3b-1111-2222-3333-444455556666");

    private readonly FakePlatform _platform = new() { PostBinding = RunWorkflows.Post, ShiftUnit = Section };
    private readonly FakeGrants _grants = new();
    private readonly RecordingMessenger _messenger = new();
    private readonly Guid _content = Guid.NewGuid();
    private readonly Guid _optional = Guid.NewGuid();
    private string _database = "";
    private Replica _replica = null!;
    private FakeProject _project = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakePost Post => _platform.Posts[PostId];
    private string Main => NewsroomWorkflows.InstanceId(Tenants.A, _project.Id);

    public async ValueTask InitializeAsync()
    {
        _project = new FakeProject { Id = Guid.NewGuid(), SectionId = Section, PostId = PostId };
        _platform.Projects[_project.Id] = _project;
        _platform.UnitCategories[Section] = ["news"];
        var post = new FakePost { Id = PostId, OwnerId = Writer };
        post.Attached.Add((_content, true));
        post.Attached.Add((_optional, false));
        _platform.Posts[PostId] = post;
        _platform.Contents[_content] = new FakeContent { Id = _content };
        _platform.Contents[_optional] = new FakeContent { Id = _optional };
        var now = DateTimeOffset.UtcNow;
        _platform.Rota.Add(new RotaMember(Producer, "writer", false, now, null));
        _platform.Rota.Add(new RotaMember(Reviewer, "reviewer", false, now, null));
        _platform.Rota.Add(new RotaMember("lee", "lead", true, now, null));
        _platform.Members.Add(new UnitMember("mona", "manager"));
        _grants.OnShift(Publisher, Section, "content.publish");
        _database = await server.NewDatabaseAsync(Ct);
        _replica = await StartReplicaAsync();
        await _replica.Engine.ImportShippedAsync(Tenants.A, Ct);
    }

    public async ValueTask DisposeAsync() => await _replica.DisposeAsync();

    private Task<Replica> StartReplicaAsync() => Replica.StartAsync(_database, _platform, _messenger,
        new Dictionary<string, string?>
        {
            ["Elsa:Decisions:RetryAfter"] = "00:00:00",
            ["Elsa:Newsroom:ManagerDelay"] = "00:00:00",
            ["Elsa:Newsroom:RetryDelay"] = "00:00:01"
        });

    [Fact]
    public async Task The_default_workflow_takes_a_post_from_approval_to_publication_on_peoples_decisions()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");
        await FinishedAsync(Main);

        Post.State.ShouldBe("Published");
        var commands = _platform.Commands.Where(c => c.ContentId is null).ToList();
        commands.Select(c => c.Type).ShouldBe(
            ["bind-run", "file-in-unit", "mark-processed", "assign", "set-state", "publish", "release-locks"]);
        commands.ShouldAllBe(c => c.RunId == Main && c.PressId == "a");
        // The person-less ones carry nobody's name; each of the others the one person who was asked, and their task once.
        commands.Where(c => c.Decision is not null).Select(c => (c.Type, c.Decision!.UserId))
            .ShouldBe([("mark-processed", Writer), ("set-state", Reviewer), ("publish", Publisher)]);
        var tasks = commands.Where(c => c.Decision is not null).Select(c => c.Decision!.TaskId).ToList();
        tasks.Distinct().Count().ShouldBe(3);
        commands.Where(c => c.Decision is not null).ShouldAllBe(c => c.CommandId == "decision:" + c.Decision!.TaskId);
        commands.Single(c => c.Type == "assign").AssigneeId.ShouldBe(Reviewer);
        // The content's own run filed and assigned it; the optional content was not waited for.
        _platform.Commands.Where(c => c.ContentId == _content).Select(c => c.Type).ShouldBe(["file-in-unit", "assign"]);
        _platform.Commands.ShouldAllBe(c => c.RunId == Main);
        foreach (var task in tasks)
        {
            var row = await RowAsync(task);
            (row.UsedAt.HasValue, row.UsedOutcome).ShouldNotBe((false, null));
        }
    }

    [Fact]
    public async Task A_run_files_its_post_in_a_Section_that_lists_the_term_of_its_category()
    {
        _platform.Change(() =>
        {
            Post.Categories = ["daily-17"];
            _platform.CategoryTerms["daily-17"] = 17;
            _platform.UnitCategories[Section] = ["17"];
        });

        await ProduceAsync();

        Post.UnitId.ShouldBe(Section);
        _platform.Commands.Where(c => c.ContentId is null).Select(c => c.Type).ShouldContain("file-in-unit");
        _project.State.ShouldNotBe(ProjectStates.NeedsModeration);
    }

    [Fact]
    public async Task A_post_sent_back_is_asked_about_again_with_new_tasks_and_no_old_answer_counts()
    {
        await ProduceAsync();
        var first = await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "return", new { reason = "Check the name." });
        var again = await AskedAsync(DecisionKinds.HandIn);
        again.Id.ShouldNotBe(first);
        Post.State.ShouldBe("Returned");
        _platform.Commands.Last(c => c.Type == "set-state").Reason.ShouldBe("Check the name.");

        // The answered task cannot be answered again.
        (await AnswerRawAsync(first, Writer, "hand-in", null)).Status.ShouldNotBe(200);
        // Nothing moves until the new question is answered.
        await Task.Delay(1500, Ct);
        Post.State.ShouldBe("Returned");

        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AskedAsync(DecisionKinds.Review);
        _platform.Commands.Count(c => c.Decision?.TaskId == first).ShouldBe(1);
    }

    [Fact]
    public async Task A_post_sent_back_twice_still_comes_round()
    {
        await ProduceAsync();
        for (var round = 0; round < 2; round++)
        {
            await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
            await AnswerAsync(DecisionKinds.Review, Reviewer, "return", new { reason = "Again." });
        }

        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");

        await FinishedAsync(Main);
        Post.State.ShouldBe("Published");
    }

    [Fact]
    public async Task A_review_whose_reviewers_shift_ends_is_handed_over_only_by_someone_who_may()
    {
        // The reviewer works a shift of their own; a second reviewer is on the first.
        _platform.Rota.RemoveAll(m => m.UserId == Reviewer);
        var theirs = new FakeShift { Id = 2, UnitId = Section, Rota = [new(Reviewer, "reviewer", false, DateTimeOffset.UtcNow, null)] };
        _platform.Shifts.Add(theirs);
        _grants.OnShift("tara", Section, "content.transfer");
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        var review = await AskedAsync(DecisionKinds.Review);
        await SignalPostAsync(); // seen on shift

        _platform.Change(() =>
        {
            _platform.Rota.Add(new RotaMember("sami", "reviewer", false, DateTimeOffset.UtcNow, null));
            theirs.Ended = true;
        });
        await SignalPostAsync();
        var handOver = await AskedAsync(DecisionKinds.HandOver);

        RunAuthorization.Read(handOver.Authorization!).NewReviewer.ShouldBe("sami");
        (await RowAsync(review.Id)).State.ShouldBe(DecisionTaskState.Cancelled);
        (await AnswerRawAsync(handOver.Id, "sami", "hand-over", null)).Status.ShouldBe(404);
        Post.ReviewerId.ShouldBe(Reviewer);
        await AnswerAsync(DecisionKinds.HandOver, "tara", "hand-over");
        var next = await AskedAsync(DecisionKinds.Review);
        next.Assignee.UserId.ShouldBe("sami");
        _platform.Commands.Last(c => c.Type == "assign").Decision!.UserId.ShouldBe("tara");
    }

    [Fact]
    public async Task Only_the_person_asked_may_answer_and_the_question_says_what_the_answer_does()
    {
        await ProduceAsync();
        var task = await AskedAsync(DecisionKinds.HandIn);

        foreach (var other in new[] { Reviewer, Publisher, "mallory" })
            (await AnswerRawAsync(task.Id, other, "hand-in", null)).Status.ShouldBe(404, other);
        (await AnswerRawAsync(task.Id, Writer, "publish", null)).Status.ShouldBe(400);
        Post.State.ShouldBe("Draft");

        var question = task.ReadQuestion();
        question.Choices.Select(c => c.Key).ShouldBe(["hand-in"]);
        question.Titles.Keys.ShouldContain("ar");
        question.Messages!["en"].ShouldContain("A story");
        var authorization = RunAuthorization.Read(task.Authorization!);
        (authorization.Kind, authorization.PostId, authorization.PressId, authorization.RunId)
            .ShouldBe((DecisionKinds.HandIn, PostId, "a", Main));
    }

    [Fact]
    public async Task An_answer_about_a_post_that_changed_since_it_was_seen_does_nothing_and_is_asked_again()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        var task = await AskedAsync(DecisionKinds.Review);
        (await ServiceAsync(service => service.GetAsync(Tenants.A, Reviewer, task.Id, Ct))).Status.ShouldBe(200);
        _platform.Change(() => Post.Version++); // edited after the reviewer looked

        (await AnswerRawAsync(task.Id, Reviewer, "approve", null)).Status.ShouldBe(200);

        var next = await AskedAsync(DecisionKinds.Review, after: task.Id);
        Post.State.ShouldBe("InReview");
        _platform.Commands.ShouldNotContain(c => c.Type == "set-state");
        (await RowAsync(task.Id)).UsedAt.ShouldNotBeNull();
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AskedAsync(DecisionKinds.Publish);
        _platform.Commands.Single(c => c.Type == "set-state").Decision!.TaskId.ShouldBe(next.Id);
    }

    [Fact]
    public async Task An_answer_Content_refuses_changes_nothing_and_the_question_comes_again()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        _platform.RefusedDeciders.Add(Publisher);

        var refused = await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");

        await AskedAsync(DecisionKinds.Publish, after: refused);
        Post.State.ShouldBe("Approved");
        (await RowAsync(refused)).UsedOutcome.ShouldBe(RunDecisionActivity.Refused);
    }

    // The publish checks

    private const string Overrider = "omar";
    private const string OverrideReason = "The editor-in-chief signed it off.";

    private static readonly object[] AltMissing =
    [
        new { module = "seo", check = "seo", level = "warning", rule = "title-length", message = "The title is long." },
        new { module = "seo", check = "seo", level = "blocks", rule = "image-alt", message = "The image has no alt text.", fix = "Describe the image." }
    ];

    /// <summary>The post approved, with the publish checks finding <see cref="AltMissing"/>, and omar holding the override.</summary>
    private async Task ApprovedWithFindingsAsync()
    {
        _grants.OnShift(Overrider, Section, "content.publish");
        _grants.Standing(Overrider, Section, PublishChecks.OverridePermission);
        _platform.BlockingChecks = AltMissing;
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
    }

    [Fact]
    public async Task When_the_publish_checks_stop_it_the_question_shows_the_findings_and_an_override_holder_publishes_anyway()
    {
        await ApprovedWithFindingsAsync();

        var stopped = await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");

        var checks = await AskedAsync(DecisionKinds.PublishChecks);
        Post.State.ShouldBe("Approved");
        (await RowAsync(stopped)).UsedOutcome.ShouldBe("AskAgain"); // decided nothing: not "Refused"
        var message = checks.ReadQuestion().Messages!["en"];
        message.ShouldContain("[blocks] seo: image-alt: The image has no alt text. (fix: Describe the image.)");
        message.ShouldContain("[warning] seo: title-length: The title is long.");
        message.IndexOf("image-alt", StringComparison.Ordinal).ShouldBeLessThan(message.IndexOf("title-length", StringComparison.Ordinal));
        checks.ReadQuestion().Messages!["ar"].ShouldContain("[يمنع النشر] seo: image-alt");
        checks.ReadQuestion().Choices.Select(c => c.Key)
            .ShouldBe(["publish-anyway", "schedule-anyway", "return", "leave"]);

        // Who does not hold the override may not choose it; and an override needs a reason.
        var notAllowed = await AnswerRawAsync(checks.Id, Publisher, "publish-anyway", new { overrideReason = OverrideReason });
        notAllowed.Status.ShouldBe(400);
        notAllowed.Problem!.Errors.ShouldHaveSingleItem().Code.ShouldBe(DecisionService.NotAllowed);
        var noReason = await AnswerRawAsync(checks.Id, Overrider, "publish-anyway", new { overrideReason = "  " });
        noReason.Status.ShouldBe(400);
        noReason.Problem!.Errors.ShouldHaveSingleItem().Field.ShouldBe(DecisionKinds.Fields.OverrideReason);

        await AnswerAsync(DecisionKinds.PublishChecks, Overrider, "publish-anyway", new { overrideReason = OverrideReason });

        await Replica.UntilAsync(() => Post.State == "Published", "the publication");
        var publish = _platform.Commands.Where(c => c.Type == "publish").ShouldHaveSingleItem();
        publish.OverrideReason.ShouldBe(OverrideReason);
        publish.Decision.ShouldBe(new CommandDecision(Overrider, checks.Id));
        (await RowAsync(checks.Id)).UsedOutcome.ShouldBe(AskToPublish.Published);
    }

    [Fact]
    public async Task A_stopped_schedule_is_scheduled_anyway_with_the_reason()
    {
        await ApprovedWithFindingsAsync();
        var at = DateTimeOffset.UtcNow.AddHours(2);
        await AnswerAsync(DecisionKinds.Publish, Publisher, "schedule", new { publishAt = at });
        var checks = await AskedAsync(DecisionKinds.PublishChecks);

        var noTime = await AnswerRawAsync(checks.Id, Overrider, "schedule-anyway", new { overrideReason = OverrideReason });
        noTime.Problem!.Errors.ShouldHaveSingleItem().Field.ShouldBe(DecisionKinds.Fields.PublishAt);
        await AnswerAsync(DecisionKinds.PublishChecks, Overrider, "schedule-anyway",
            new { overrideReason = OverrideReason, publishAt = at });

        await Replica.UntilAsync(() => Post.State == "Scheduled", "the schedule");
        var schedule = _platform.Commands.Where(c => c.Type == "schedule").ShouldHaveSingleItem();
        schedule.OverrideReason.ShouldBe(OverrideReason);
        schedule.PublishAt!.Value.ShouldBe(at, TimeSpan.FromSeconds(1));
        schedule.Decision!.UserId.ShouldBe(Overrider);
    }

    [Fact]
    public async Task Someone_without_the_override_sends_the_post_back_from_the_findings()
    {
        await ApprovedWithFindingsAsync();
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");

        await AnswerAsync(DecisionKinds.PublishChecks, Publisher, "return", new { reason = "Add the alt text." });

        await Replica.UntilAsync(() => Post.State == "Returned", "the return");
        _platform.Commands.ShouldNotContain(c => c.Type == "publish" || c.OverrideReason != null);
        var back = _platform.Commands.Where(c => c.Type == "set-state" && c.State == "returned").ShouldHaveSingleItem();
        back.Decision!.UserId.ShouldBe(Publisher);
    }

    [Fact]
    public async Task Left_as_it_is_nothing_is_asked_until_the_post_changes_and_then_it_is_asked_from_the_start()
    {
        await ApprovedWithFindingsAsync();
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");
        var left = await AnswerAsync(DecisionKinds.PublishChecks, Publisher, "leave");

        await SignalPostAsync(); // nothing changed
        await _replica.SweepAsync(Tenants.A);
        await Task.Delay(1500, Ct);
        (await OpenTasksAsync()).ShouldBeEmpty();
        (await RowAsync(left)).UsedOutcome.ShouldBe("AskAgain");
        Post.State.ShouldBe("Approved");

        // The alt text is added: a new version, and the checks find nothing now.
        _platform.Change(() =>
        {
            _platform.BlockingChecks = null;
            Post.Version++;
        });
        await SignalPostAsync();

        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");
        await Replica.UntilAsync(() => Post.State == "Published", "the publication");
        _platform.Commands.Where(c => c.Type == "publish").ShouldHaveSingleItem().OverrideReason.ShouldBeNull();
    }

    [Fact]
    public async Task An_override_Content_refuses_asks_the_findings_again_for_someone_who_holds_it()
    {
        await ApprovedWithFindingsAsync();
        _platform.RefusedOverrides.Add(Overrider);
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish");

        var refused = await AnswerAsync(DecisionKinds.PublishChecks, Overrider, "publish-anyway",
            new { overrideReason = OverrideReason });

        var again = await AskedAsync(DecisionKinds.PublishChecks, after: refused);
        again.ReadQuestion().Messages!["en"].ShouldContain("image-alt");
        Post.State.ShouldBe("Approved");
        (await RowAsync(refused)).UsedOutcome.ShouldBe("AskAgain");
    }

    private async Task<List<DecisionTaskRow>> OpenTasksAsync() =>
        await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.State == DecisionTaskState.Open).ToListAsync(Ct));

    [Fact]
    public async Task A_run_goes_on_after_a_restart_and_an_answer_is_still_used_once()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        var review = await AskedAsync(DecisionKinds.Review);
        await _replica.DisposeAsync();
        _replica = await StartReplicaAsync();

        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AskedAsync(DecisionKinds.Publish);
        await SignalPostAsync();
        await _replica.SweepAsync(Tenants.A);

        _platform.Commands.Count(c => c.Decision?.TaskId == review.Id).ShouldBe(1);
        _platform.Commands.Count(c => c.Type == "bind-run").ShouldBe(1);
        (await _replica.InstancesAsync(Tenants.A)).ShouldNotContain(i => i.SubStatus == WorkflowSubStatus.Faulted);
    }

    [Fact]
    public async Task A_scheduled_post_is_published_when_due_and_taken_down_when_the_decider_said()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AnswerAsync(DecisionKinds.Publish, Publisher, "schedule",
            new { publishAt = DateTimeOffset.UtcNow.AddSeconds(2).ToString("O") });
        await FinishedAsync(Main);

        Post.State.ShouldBe("Published");
        var due = _platform.Commands.Single(c => c.Type == "publish");
        due.Decision.ShouldBeNull(); // the scheduler's right was checked when they scheduled
    }

    [Fact]
    public async Task Taking_a_post_down_later_is_a_second_decision_and_leaves_a_republication_alone()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish", new { takeDownLater = true });
        var takeDown = await AskedAsync(DecisionKinds.TakeDown);

        await AnswerAsync(DecisionKinds.TakeDown, Publisher, "take-down",
            new { at = DateTimeOffset.UtcNow.AddSeconds(4).ToString("O") });
        await Task.Delay(1000, Ct);
        Post.State.ShouldBe("Published"); // not before its time
        await FinishedAsync(Main);

        Post.State.ShouldBe("Approved");
        var unpublish = _platform.Commands.Single(c => c.Type == "unpublish");
        (unpublish.Decision!.UserId, unpublish.Decision.TaskId).ShouldBe((Publisher, takeDown.Id));
    }

    [Fact]
    public async Task A_person_who_published_it_again_meanwhile_is_not_undone()
    {
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "approve");
        await AnswerAsync(DecisionKinds.Publish, Publisher, "publish", new { takeDownLater = true });
        await AskedAsync(DecisionKinds.TakeDown);
        await AnswerAsync(DecisionKinds.TakeDown, Publisher, "take-down",
            new { at = DateTimeOffset.UtcNow.AddSeconds(3).ToString("O") });
        _platform.Change(() =>
        {
            Post.PublishedAt = DateTimeOffset.UtcNow.AddMinutes(1);
            Post.Version++;
        });

        await FinishedAsync(Main);

        Post.State.ShouldBe("Published");
        _platform.Commands.ShouldNotContain(c => c.Type == "unpublish");
    }

    [Fact]
    public async Task A_late_task_alerts_its_holder_then_the_lead_then_the_manager_once_and_moves_nothing()
    {
        _platform.ProcessingMinutes = 0;
        await ProduceAsync();
        await AskedAsync(DecisionKinds.HandIn);

        await Replica.UntilAsync(() => Missed().Any(m => m.Target == Writer), "the writer's alert");
        await SignalPostAsync();
        await SignalPostAsync();

        Missed().Count(m => m.Target == Writer).ShouldBe(1);
        Missed().ShouldNotContain(m => m.Target == "mona"); // four hours later, as the file says
        Post.State.ShouldBe("Draft");

        IEnumerable<SentMessage> Missed() => _messenger.Sent.Where(m =>
            m.Type == Deadline.MissedNotification && m.Payload.GetRawText().Contains("\"contentId\":null"));
    }

    [Fact]
    public async Task A_content_task_still_open_after_the_reassign_time_goes_to_someone_else_on_shift_once()
    {
        _platform.ProcessingMinutes = 0;
        _platform.Rota.Add(new RotaMember("zed", "writer", false, DateTimeOffset.UtcNow, null));
        await _replica.DisposeAsync();
        _replica = await Replica.StartAsync(_database, _platform, _messenger, new Dictionary<string, string?>
        {
            ["Elsa:Decisions:RetryAfter"] = "00:00:00",
            ["Elsa:Newsroom:ManagerDelay"] = "00:00:00",
            ["Elsa:Newsroom:RetryDelay"] = "00:00:01",
            ["Elsa:Newsroom:ReassignAfter"] = "00:00:00"
        });

        await _replica.ApproveAsync(Tenants.A, _project);

        await Replica.UntilAsync(() => _platform.Contents[_content].AssigneeId == "zed", "the content given to the other writer");
        await Replica.UntilAsync(() => _messenger.Sent.Any(m => m.Type == "workflow.task-reassigned" && m.Target == Producer),
            "the old holder told");
        await SignalPostAsync();
        _platform.Commands.Count(c => c.ContentId == _content && c.Type == "assign").ShouldBe(2); // wren, then zed; never a third
    }

    [Fact]
    public async Task A_workflow_of_another_press_or_with_a_step_a_press_may_not_use_starts_nothing()
    {
        await PublishLabelledAsync("of-b", "b", new RunReleaseLocks());
        await PublishLabelledAsync("of-a-bad", "a",
            new Sequence { Activities = { new RunReleaseLocks(), new PublishEvent() } });
        await _replica.PublishAsync(Tenants.A, new Sequence { Activities = { new WriteLine("x") } }, "no-run-steps");

        foreach (var definition in new[] { "of-b", "of-a-bad", "no-run-steps" })
        {
            await Should.ThrowAsync<RunRefusedException>(() => StartAsync(definition), definition);
            (await BindingAsync(Tenants.A, Main)).ShouldBeNull(definition);
        }

        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
        _platform.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_workflow_of_another_domain_never_starts_as_a_newsroom_run()
    {
        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = "of-hr";
            definition.Name = "of-hr";
            definition.MaterializerName = global::Elsa.Workflows.Management.Materializers.JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(new WriteLine("x"));
            definition.CustomProperties = new Dictionary<string, object> { ["softsquare.domain"] = "hr" };
            var result = await publisher.PublishAsync(definition, ct);
            result.Succeeded.ShouldBeTrue(string.Join('|', result.ValidationErrors.Select(e => e.Message)));
            return true;
        });

        var refused = await Should.ThrowAsync<RunRefusedException>(() => StartAsync("of-hr"));

        refused.Message.ShouldContain("belongs to domain 'hr'");
        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
    }

    // A workflow a moderator chose

    [Fact]
    public async Task The_chosen_post_workflow_binds_the_run_with_the_posts_end_time_and_no_task_is_due_after_it()
    {
        var ends = DateTimeOffset.UtcNow.AddMinutes(5);
        Choose(RunWorkflows.Post, 1, "a", ends);
        _platform.ProcessingMinutes = 600;

        await ProduceAsync();

        var handIn = await AskedAsync(DecisionKinds.HandIn);
        var binding = (await BindingAsync(Tenants.A, Main)).ShouldNotBeNull();
        binding.PressId.ShouldBe("a");
        binding.EndsAt!.Value.ShouldBe(ends, TimeSpan.FromMilliseconds(1));
        handIn.DueAt.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(ends.AddMilliseconds(1));
        _platform.Commands.Count(c => c.Type == "bind-run" && c.ContentId is null).ShouldBe(1);
    }

    [Fact]
    public async Task The_posts_timeline_says_when_it_and_each_waiting_step_are_due_and_nothing_of_who_or_what_was_answered()
    {
        var ends = DateTimeOffset.UtcNow.AddMinutes(30);
        Choose(RunWorkflows.Post, 1, "a", ends);
        _platform.ProcessingMinutes = 600;
        await ProduceAsync();
        await AnswerAsync(DecisionKinds.HandIn, Writer, "hand-in");
        await AnswerAsync(DecisionKinds.Review, Reviewer, "return", new { reason = "a-reason-nobody-else-sees" });
        var again = await AskedAsync(DecisionKinds.HandIn);

        var timeline = (await _replica.InTenantAsync(Tenants.A,
            (services, ct) => services.GetRequiredService<RunTimelineReader>().ReadAsync(Main, ct))).ShouldNotBeNull();

        timeline.EndsAt.ShouldNotBeNull().ShouldBe(ends, TimeSpan.FromMilliseconds(1));
        var waiting = timeline.Steps.Where(s => s.Status == "waiting").ShouldHaveSingleItem();
        waiting.Type.ShouldBe("SoftSquare.Newsroom.AskToHandIn");
        waiting.DueAt.ShouldNotBeNull().ShouldBe(again.DueAt!.Value);
        timeline.Steps.Where(s => s.Status != "waiting").ShouldAllBe(s => s.DueAt == null);
        // The shipped workflow's step names are internal ids.
        timeline.Steps.ShouldAllBe(s => s.Name == null);
        var json = JsonSerializer.Serialize(timeline, JsonSerializerOptions.Web);
        foreach (var hidden in new[]
                 {
                     "a-reason-nobody-else-sees", Writer, Reviewer, Producer, Publisher, "hand-in", "handIn", "Returned"
                 })
            json.ShouldNotContain($"\"{hidden}\"");
        json.ShouldNotContain("a-reason-nobody-else-sees");
    }

    [Fact]
    public async Task Exactly_the_chosen_version_runs_though_a_newer_one_is_published()
    {
        await PublishVersionsAsync("two-versions", "a");
        Choose("two-versions", 1, "a");

        await _replica.ApproveAsync(Tenants.A, _project);

        await Replica.UntilAsync(() => _platform.Count("newsroom/projects") > 0, "the project to be read");
        var instance = (await _replica.InstancesAsync(Tenants.A)).ShouldHaveSingleItem();
        instance.Version.ShouldBe(1);
        // Not a run workflow: it is checked against the press, but nothing is bound to the post.
        (await BindingAsync(Tenants.A, Main)).ShouldBeNull();
    }

    [Fact]
    public async Task A_chosen_workflow_of_another_press_or_that_is_a_draft_or_has_no_version_starts_nothing()
    {
        // Not run workflows: before a workflow was chosen, nothing checked these against the press.
        await PublishLabelledAsync("plain-of-b", "b", new WriteLine("b"));
        await PublishLabelledAsync("plain-of-a", "a", new WriteLine("a"));
        await PublishLabelledAsync("calls-out", "a", new PublishEvent());
        await SaveDraftAsync("draft-of-a", "a", new WriteLine("draft"));

        var refused = new (string Definition, int? Version, string Press)[]
        {
            ("plain-of-b", 1, "a"),
            // NewsRoom says the post is of press b; Content says a, whose label the definition has.
            ("plain-of-a", 1, "b"),
            (RunWorkflows.Post, 1, "b"),
            ("calls-out", 1, "a"),
            ("draft-of-a", 1, "a"),
            ("plain-of-a", null, "a")
        };
        foreach (var (definition, version, press) in refused)
        {
            Choose(definition, version, press);
            await Should.ThrowAsync<RunRefusedException>(
                () => _replica.ApproveAsync(Tenants.A, _project), $"{definition} v{version} chosen for {press}");
        }

        // A version nobody has.
        Choose("plain-of-a", 9, "a");
        await Should.ThrowAsync<PlatformUnavailableException>(() => _replica.ApproveAsync(Tenants.A, _project));

        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
        (await BindingAsync(Tenants.A, Main)).ShouldBeNull();
        _platform.Commands.ShouldBeEmpty();
    }

    private void Choose(string definitionId, int? version, string press, DateTimeOffset? endsAt = null)
    {
        _platform.PostBinding = definitionId;
        _platform.PostBindingVersion = version;
        _platform.PostBindingPress = press;
        _platform.PostBindingEndsAt = endsAt;
    }

    private async Task PublishVersionsAsync(string definitionId, string press)
    {
        await PublishLabelledAsync(definitionId, press, new WriteLine("one"));
        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
            var next = (await publisher.GetDraftAsync(definitionId, VersionOptions.Latest, ct))!;
            next.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(new WriteLine("two"));
            (await publisher.PublishAsync(next, ct)).Succeeded.ShouldBeTrue();
            next.Version.ShouldBe(2);
            return true;
        });
    }

    private Task SaveDraftAsync(string definitionId, string press, IActivity root) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = definitionId;
            definition.Name = definitionId;
            definition.MaterializerName = global::Elsa.Workflows.Management.Materializers.JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(root);
            definition.CustomProperties = new Dictionary<string, object> { [PressLabel.Property] = press };
            await publisher.SaveDraftAsync(definition, ct);
            return true;
        });

    [Fact]
    public async Task A_run_step_does_nothing_in_a_run_the_engine_did_not_bind_whatever_ids_it_is_given()
    {
        await _replica.PublishAsync(Tenants.A, new RunReleaseLocks { Id = "release" }, "by-hand");
        Post.RunId = "someone";

        // Started through Elsa itself, with the input a forger would choose.
        var instance = await RunByHandAsync("by-hand", "forged-1", new() { ["postId"] = "42", ["runId"] = "someone" });

        await FaultedAsync(instance);
        _platform.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task Another_workflow_under_a_bound_runs_id_gets_nothing_of_it()
    {
        await _replica.PublishAsync(Tenants.A, new RunReleaseLocks { Id = "release" }, "intruder");
        await BindByHandAsync("taken", "the-real-one");
        Post.RunId = "taken";

        await FaultedAsync(await RunByHandAsync("intruder", "taken"));

        _platform.Commands.ShouldBeEmpty();
        (await BindingAsync(Tenants.B, "taken")).ShouldBeNull(); // a binding is its tenant's only
    }

    [Fact]
    public async Task An_older_activity_that_takes_a_post_as_input_does_not_run_in_a_bound_run()
    {
        await _replica.PublishAsync(Tenants.A, new PublishPost { Id = "publish", PostId = new("99") }, "old-step");
        await BindByHandAsync("bound-old", "old-step");

        await FaultedAsync(await RunByHandAsync("old-step", "bound-old"));

        _platform.Count("posts/99").ShouldBe(0);
    }

    [Fact]
    public async Task A_post_that_belongs_to_another_run_or_press_is_left_alone()
    {
        await _replica.PublishAsync(Tenants.A, new RunReleaseLocks { Id = "release" }, "release-only");
        await BindByHandAsync("mine", "release-only");
        Post.RunId = "another-run";

        await FaultedAsync(await RunByHandAsync("release-only", "mine"));

        _platform.Commands.ShouldBeEmpty();
    }

    // The run as a whole

    /// <summary>Approves the project and hands in the required content.</summary>
    private async Task ProduceAsync()
    {
        await _replica.ApproveAsync(Tenants.A, _project);
        await Replica.UntilAsync(() => _platform.Contents[_content].AssigneeId == Producer, "the content's task");
        _platform.Change(() =>
        {
            _platform.Contents[_content].AcceptedRevision = 1;
            _platform.Contents[_content].Stage = "accepted";
        });
        await _replica.DeliverAsync(Tenants.A, "content.work-item-completed.v1", $"content:content:{_content:D}", new { });
        await SignalPostAsync();
    }

    private Task SignalPostAsync() =>
        _replica.DeliverAsync(Tenants.A, "content.post-changed.v1", $"content:post:{PostId}", new { });

    private async Task FinishedAsync(string instanceId)
    {
        var until = DateTime.UtcNow.AddSeconds(40);
        while (true)
        {
            var instance = (await _replica.InstancesAsync(Tenants.A)).FirstOrDefault(i => i.Id == instanceId);
            if (instance?.Status == WorkflowStatus.Finished)
            {
                instance.SubStatus.ShouldBe(WorkflowSubStatus.Finished);
                return;
            }

            if (DateTime.UtcNow > until)
                throw new TimeoutException($"The run did not finish: {instance?.SubStatus} " + await DiagnoseAsync());
            await Task.Delay(300, Ct);
        }
    }

    private async Task FaultedAsync(string instanceId)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var instance = (await _replica.InstancesAsync(Tenants.A)).FirstOrDefault(i => i.Id == instanceId);
            if (instance?.SubStatus == WorkflowSubStatus.Faulted || instance?.WorkflowState.Incidents.Count > 0) return;
            if (DateTime.UtcNow > until) throw new TimeoutException($"The run did not fault: {instance?.SubStatus}");
            await Task.Delay(200, Ct);
        }
    }

    private async Task<string> DiagnoseAsync()
    {
        var instances = await _replica.InstancesAsync(Tenants.A);
        var tasks = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().ToListAsync(Ct));
        return string.Join("; ", instances.Select(i =>
                   $"{i.DefinitionId}={i.SubStatus} {string.Join("|", i.WorkflowState.Incidents.Select(x => x.Message))}")) +
               " tasks: " + string.Join(", ", tasks.Select(t => $"{RunAuthorization.Read(t.Authorization!).Kind}={t.State}/{t.UsedOutcome}")) +
               " commands: " + string.Join(", ", _platform.Commands.Select(c => c.Type)) + $" post: {Post.State}";
    }

    // Decisions

    private async Task<DecisionTaskRow> AskedAsync(string kind, DecisionTaskRow? after = null) =>
        await AskedAsync(kind, after?.Id);

    private async Task<DecisionTaskRow> AskedAsync(string kind, string? after)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var open = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking()
                .Where(t => t.State == DecisionTaskState.Open).ToListAsync(Ct));
            if (open.FirstOrDefault(t => t.Id != after && RunAuthorization.Read(t.Authorization!).Kind == kind) is { } found)
            {
                // Asked, and its wait saved.
                await UntilWaitingAsync(found);
                return found;
            }

            if (DateTime.UtcNow > until)
                throw new TimeoutException($"No open '{kind}' question. {await DiagnoseAsync()}");
            await Task.Delay(200, Ct);
        }
    }

    private async Task UntilWaitingAsync(DecisionTaskRow row)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (await _replica.InTenantAsync(Tenants.A,
                   (services, ct) => services.GetRequiredService<DecisionDelivery>().StateAsync(row, ct)) !=
               DecisionRunState.Waiting)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The run does not wait for its question.");
            await Task.Delay(100, Ct);
        }
    }

    private async Task<string> AnswerAsync(string kind, string user, string choice, object? fields = null)
    {
        var task = await AskedAsync(kind, (string?)null);
        (await ServiceAsync(service => service.GetAsync(Tenants.A, user, task.Id, Ct))).Status.ShouldBe(200);
        var answer = await AnswerRawAsync(task.Id, user, choice, fields);
        answer.Status.ShouldBe(200, JsonSerializer.Serialize(answer.Problem));
        return task.Id;
    }

    private Task<DecisionResult> AnswerRawAsync(string task, string user, string choice, object? fields) =>
        ServiceAsync(service => service.AnswerAsync(Tenants.A, user, task, new DecisionAnswerRequest(choice)
        {
            Fields = fields is null ? null : JsonSerializer.SerializeToElement(fields)
        }, Ct));

    private async Task<DecisionResult> ServiceAsync(Func<DecisionService, Task<DecisionResult>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await work(new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
            _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance));
    }

    private async Task<T> DatabaseAsync<T>(Func<WorkflowEventsDbContext, Task<T>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await work(scope.ServiceProvider.GetRequiredService<WorkflowEventsDbContext>());
    }

    private async Task<DecisionTaskRow> RowAsync(string task) =>
        await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().FirstAsync(t => t.Id == task, Ct));

    // Starting and binding by hand

    private Task<string?> StartAsync(string definitionId) => _replica.InTenantAsync(Tenants.A, (services, ct) =>
        services.GetRequiredService<NewsroomWorkflows>()
            .StartRunAsync(new RunSubject(_project.Id, PostId, Section), definitionId, ct));

    private Task PublishLabelledAsync(string definitionId, string press, IActivity root) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = definitionId;
            definition.Name = definitionId;
            definition.MaterializerName = global::Elsa.Workflows.Management.Materializers.JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(root);
            definition.CustomProperties = new Dictionary<string, object> { [PressLabel.Property] = press };
            (await publisher.PublishAsync(definition, ct)).Succeeded.ShouldBeTrue();
            return true;
        });

    private Task<string> RunByHandAsync(string definitionId, string instanceId, Dictionary<string, object>? input = null) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId, ct);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(definitionId, VersionOptions.Published),
                Input = input
            }, ct);
            return instanceId;
        });

    private Task BindByHandAsync(string instanceId, string definitionId) =>
        _replica.Engine.Services.GetRequiredService<IRunBindings>().InStoreAsync(Tenants.A, (store, ct) =>
            store.AddAsync(new RunBindingRow
            {
                InstanceId = instanceId, RootInstanceId = instanceId, ProjectId = _project.Id, PostId = PostId,
                PressId = "a", SectionId = Section, DefinitionId = definitionId, CreatedAt = DateTimeOffset.UtcNow
            }, ct), Ct);

    private Task<RunBindingRow?> BindingAsync(string tenant, string instanceId) =>
        _replica.Engine.Services.GetRequiredService<IRunBindings>()
            .InStoreAsync(tenant, (store, ct) => store.FindAsync(instanceId, ct), Ct);
}
