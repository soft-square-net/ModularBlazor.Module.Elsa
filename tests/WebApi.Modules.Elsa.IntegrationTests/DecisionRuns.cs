using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Carter;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.WorkItems;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>Ask user, from publishing to the answer, and what a run's timeline shows.</summary>
[Collection(EngineTests.Collection)]
public class DecisionRuns(PostgresServer server) : IAsyncLifetime
{
    private const string Definition = "ask-flow";
    /// <summary>As a run's <c>unitId</c> variable writes it: with dashes.</summary>
    private const string Unit = "7f1d2c3b-1111-2222-3333-444455556666";

    private static readonly Guid UnitId = Guid.Parse(Unit);
    private const string Secret = "a-note-nobody-else-sees";

    private readonly FakePlatform _platform = new();
    private readonly FakeGrants _grants = new();
    private Replica _replica = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _replica = await Replica.StartAsync(
        await server.NewDatabaseAsync(Ct), _platform, new RecordingMessenger(),
        new Dictionary<string, string?> { ["Elsa:Decisions:RetryAfter"] = "00:00:00" });

    public ValueTask DisposeAsync() => _replica.DisposeAsync();

    // Who may answer

    [Fact]
    public async Task OnlyTheAskedUserAnswersAndTheRunGoesOnThroughTheirChoice()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        (await GetAsync("uma", task)).Task!.CanAnswer.ShouldBeTrue();
        (await GetAsync("mallory", task)).Status.ShouldBe(404);
        (await GetAsync(null, task)).Status.ShouldBe(404);
        (await AnswerAsync("mallory", task, "approve", Note(Secret))).Status.ShouldBe(404);
        (await AnswerAsync("uma", task, "delete", Note(Secret))).Status.ShouldBe(400);
        (await AnswerAsync("uma", task, "approve", null)).Problem!.Errors!.ShouldHaveSingleItem().Field.ShouldBe("note");
        (await RunAsync(run)).SubStatus.ShouldBe(WorkflowSubStatus.Suspended);

        var answered = await AnswerAsync("uma", task, "approve", Note(Secret));

        answered.Status.ShouldBe(200);
        answered.Task!.State.ShouldBe(DecisionTaskState.Answered);
        await FinishesAsync(run);
        var row = await RowAsync(task);
        (row.AnsweredBy, row.Choice, row.ClosedAt.HasValue, row.DeliveredAt.HasValue).ShouldBe(("uma", "approve", true, true));
        row.Fields!.ShouldContain(Secret);
        var steps = (await TimelineAsync(run))!.Steps;
        steps.Select(s => s.Name).ShouldBe(["Editor decides", "Approved"]);
        steps.ShouldAllBe(s => s.Status == "completed");
        // The question and its answer, each with its work-item event.
        (await OutboxAsync()).Count.ShouldBe(2);
        // Whoever answered may still read what they said; nobody else.
        (await GetAsync("uma", task)).Task!.Answer!.UserId.ShouldBe("uma");
        (await GetAsync("mallory", task)).Status.ShouldBe(404);
        // A second answer changes nothing.
        var again = await AnswerAsync("uma", task, "reject", Note("again"));
        (again.Status, again.Problem!.State).ShouldBe((409, DecisionTaskState.Answered));
        (await RowAsync(task)).Choice.ShouldBe("approve");
        (await OutboxAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task AnAnswerGivenWhileActingRecordsBothPeople()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        // Ahmed acts as Uma (impersonation): the answer is Uma's, and the row names Ahmed as who gave it.
        var answered = await WithServiceAsync(Tenants.A, service =>
            service.AnswerAsync(Tenants.A, "uma", task, new DecisionAnswerRequest("approve") { Fields = Note(Secret) }, Ct, actorId: "ahmed"));

        answered.Status.ShouldBe(200);
        await FinishesAsync(run);
        var row = await RowAsync(task);
        (row.AnsweredBy, row.AnsweredByActor).ShouldBe(("uma", "ahmed"));
    }

    [Fact]
    public async Task AnAnswerGivenInPersonNamesNoActor()
    {
        var (_, task) = await StartAsync(AskOneUser("uma"));

        (await AnswerAsync("uma", task, "approve", Note(Secret))).Status.ShouldBe(200);

        (await RowAsync(task)).AnsweredByActor.ShouldBeNull();
    }

    [Fact]
    public async Task ARoleIsWhoeverHoldsItOnARunningShiftOfTheUnitNowAndTheFirstAnswerWins()
    {
        _grants.OnShift("anna", UnitId, "content.review");
        _grants.OnShift("bert", UnitId, "content.review");
        _grants.OnShift("ended", UnitId, "content.review", until: DateTimeOffset.UtcNow.AddMinutes(-1));
        _grants.OnShift("other-unit", Guid.NewGuid(), "content.review");
        _grants.OnShift("other-role", UnitId, "content.write");
        _grants.Standing("standing", UnitId, "content.review");
        var (run, task) = await StartAsync(Ask(ask =>
        {
            ask.UnitId = new Input<string?>(Unit);
            ask.RolePermission = new Input<string?>("content.review");
        }, fields: null));

        // Asked with dashes, kept and told to "My work" as the shift grants write the unit: both compare it as text.
        (await RowAsync(task)).AssigneeUnitId.ShouldBe(UnitId.ToString("N"));
        (await WorkItemsAsync()).ShouldHaveSingleItem().UnitId.ShouldBe(UnitId.ToString("N"));

        foreach (var outsider in new[] { "ended", "other-unit", "other-role", "standing" })
        {
            (await GetAsync(outsider, task)).Status.ShouldBe(404, outsider);
            (await AnswerAsync(outsider, task, "approve", null)).Status.ShouldBe(404, outsider);
        }

        var answers = await Task.WhenAll(AnswerAsync("anna", task, "approve", null), AnswerAsync("bert", task, "reject", null));

        answers.Select(a => a.Status).Order().ShouldBe([200, 409]);
        await FinishesAsync(run);
        var winner = answers.Single(a => a.Status == 200).Task!.Answer!;
        (await RowAsync(task)).AnsweredBy.ShouldBe(winner.UserId);
        (await TimelineAsync(run))!.Steps.Select(s => s.Name)
            .ShouldBe(["Editor decides", winner.Choice == "approve" ? "Approved" : "Rejected"]);
        (await OutboxAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task AQuestionStoredWithADashedUnitReachesItsShiftAndNobodyElseAfterTheSweep()
    {
        _grants.OnShift("anna", UnitId, "content.review");
        _grants.OnShift("other-unit", Guid.NewGuid(), "content.review");
        _grants.OnShift("other-role", UnitId, "content.write");
        _grants.Standing("standing", UnitId, "content.review");
        var (run, task) = await StartAsync(AskRole(Unit));
        await StoredAsBeforeAsync(task, Unit);
        (await GetAsync("anna", task)).Status.ShouldBe(404, "as before: nobody matches the dashed unit");
        var told = (await WorkItemsAsync()).Count;

        await SweepAsync(); // at once: not only after the grace that open questions are otherwise given

        var row = await RowAsync(task);
        (row.AssigneeUnitId, row.State).ShouldBe((UnitId.ToString("N"), DecisionTaskState.Open));
        var items = await WorkItemsAsync();
        items.Count.ShouldBe(told + 1);
        var item = items.MaxBy(i => i.Sequence)!;
        (item.UnitId, item.State, item.Sequence).ShouldBe((UnitId.ToString("N"), DecisionTasks.OpenState, row.Version));
        item.Assignee.ShouldBe(WorkItemAssignee.Role("content.review"));
        await SweepAsync();
        (await WorkItemsAsync()).Count.ShouldBe(told + 1, "told once");

        foreach (var outsider in new[] { "other-unit", "other-role", "standing" })
        {
            (await GetAsync(outsider, task)).Status.ShouldBe(404, outsider);
            (await AnswerAsync(outsider, task, "approve", null)).Status.ShouldBe(404, outsider);
        }

        (await GetAsync("anna", task)).Task!.CanAnswer.ShouldBeTrue();
        (await AnswerAsync("anna", task, "approve", null)).Status.ShouldBe(200);
        await FinishesAsync(run);
    }

    [Fact]
    public async Task AUnitThatIsNoGuidIsLeftAsWritten()
    {
        var (_, task) = await StartAsync(AskRole("desk-news"));
        var version = (await RowAsync(task)).Version;

        await SweepAsync();

        var row = await RowAsync(task);
        (row.AssigneeUnitId, row.Version).ShouldBe(("desk-news", version));
        (await WorkItemsAsync()).ShouldHaveSingleItem().UnitId.ShouldBe("desk-news");
    }

    [Fact]
    public async Task AnotherTenantNeitherSeesNorAnswersTheTask()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        (await GetAsync("uma", task, Tenants.B)).Status.ShouldBe(404);
        (await AnswerAsync("uma", task, "approve", Note("x"), Tenants.B)).Status.ShouldBe(404);

        (await RunAsync(run)).SubStatus.ShouldBe(WorkflowSubStatus.Suspended);
        (await RowAsync(task)).State.ShouldBe(DecisionTaskState.Open);
    }

    // The run

    [Fact]
    public async Task ACancelledRunTakesItsQuestionBack()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(run, ct);
            await client.CancelAsync(ct);
            return true;
        });

        await UntilStateAsync(task, DecisionTaskState.Cancelled);
        var answer = await AnswerAsync("uma", task, "approve", Note("late"));
        (answer.Status, answer.Problem!.State).ShouldBe((409, DecisionTaskState.Cancelled));
        (await GetAsync("uma", task)).Task!.CanAnswer.ShouldBeFalse();
        (await RowAsync(task)).AnsweredBy.ShouldBeNull();
        (await OutboxAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ARunThatStoppedWaitingWithoutTellingLosesItsQuestionInTheSweep()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));
        await SweepAsync(grace: "00:00:00");
        (await RowAsync(task)).State.ShouldBe(DecisionTaskState.Open, "the run still waits");

        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
            await services.GetRequiredService<IBookmarkStore>().DeleteAsync(new BookmarkFilter { WorkflowInstanceId = run }, ct));
        await SweepAsync(grace: "00:00:00");

        (await RowAsync(task)).State.ShouldBe(DecisionTaskState.Cancelled);
    }

    [Fact]
    public async Task ResumingTheWaitWithoutAnAnswerDoesNotAnswerIt()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        // As Elsa's API could: the bookmark resumed with whatever input the caller likes.
        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            await services.GetRequiredService<IWorkflowResumer>().ResumeAsync(
                new BookmarkFilter { WorkflowInstanceId = run },
                new ResumeBookmarkOptions { Input = new Dictionary<string, object> { ["Choice"] = "approve" } },
                ct);
            return true;
        });

        (await RunAsync(run)).SubStatus.ShouldBe(WorkflowSubStatus.Suspended);
        (await RowAsync(task)).State.ShouldBe(DecisionTaskState.Open);
        (await _replica.BookmarksAsync(Tenants.A)).Count.ShouldBe(1);
        (await AnswerAsync("uma", task, "reject", Note("real"))).Status.ShouldBe(200);
        await FinishesAsync(run);
        (await TimelineAsync(run))!.Steps.Select(s => s.Name).ShouldBe(["Editor decides", "Rejected"]);
    }

    [Fact]
    public async Task AnAnswerTheWorkflowDidNotHearIsDeliveredByTheSweep()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));

        // Stored, and then the process died.
        await StoreAsync(async store =>
        {
            var row = (await store.FindAsync(task, Ct))!;
            return await store.AnswerAsync(row, "approve", new Dictionary<string, JsonElement>(), "uma", Ct);
        });
        (await RunAsync(run)).SubStatus.ShouldBe(WorkflowSubStatus.Suspended);

        await SweepAsync();

        await FinishesAsync(run);
        (await RowAsync(task)).DeliveredAt.ShouldNotBeNull();
    }

    // Publishing

    public static TheoryData<string, string> Unpublishable => new()
    {
        { "list-field", "is not supported" },
        { "computed-choices", "must be written in the activity" },
        { "both-assignees", "and not both" },
        { "nobody", "and not both" },
        { "no-title", "English title" },
        { "no-choices", "choices" },
        { "bad-due", "time span" }
    };

    [Theory]
    [MemberData(nameof(Unpublishable))]
    public async Task AWorkflowWhoseAskUserCouldNotAskIsNotPublished(string fault, string expected)
    {
        var computed = new Variable<ICollection<string>>("keys", ["approve"]) { Id = "keys" };
        var flow = Ask(ask =>
        {
            ask.UserId = new Input<string?>("uma");
            switch (fault)
            {
                case "list-field":
                    ask.FieldsSchema = new Input<string?>(
                        """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}""");
                    break;
                case "computed-choices":
                    ask.Choices = new Input<ICollection<string>>(computed);
                    break;
                case "both-assignees": ask.UnitId = new Input<string?>(Unit); break;
                case "nobody": ask.UserId = new Input<string?>((string?)null); break;
                case "no-title": ask.Title = new Input<string?>(""); break;
                case "no-choices": ask.Choices = new Input<ICollection<string>>(new List<string>()); break;
                case "bad-due": ask.DueAfter = new Input<string?>("tomorrow"); break;
            }
        }, fields: null);

        flow.Variables.Add(computed);

        var result = await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = fault;
            definition.Name = fault;
            definition.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(flow);
            return await publisher.PublishAsync(definition, ct);
        });

        result.Succeeded.ShouldBeFalse();
        var problems = string.Join(" | ", result.ValidationErrors.Select(e => e.Message));
        problems.ShouldContain(expected, Case.Insensitive);
        problems.ShouldContain("Ask user 'Editor decides'");
    }

    // The timeline

    [Fact]
    public async Task TheTimelineSaysWhatHappenedAndNothingElse()
    {
        var (run, task) = await StartAsync(AskOneUser("uma"));
        var waiting = (await TimelineAsync(run))!;
        (waiting.Status, waiting.Steps.ShouldHaveSingleItem().Status).ShouldBe(("waiting", "waiting"));

        await AnswerAsync("uma", task, "approve", Note(Secret));
        await FinishesAsync(run);
        var timeline = (await TimelineAsync(run))!;

        timeline.Status.ShouldBe("completed");
        var json = JsonSerializer.Serialize(timeline, JsonSerializerOptions.Web);
        foreach (var hidden in new[] { Secret, "uma", "Publish this story?", "approved-by-the-editor", "send-back" })
            json.ShouldNotContain(hidden);
        // Its whole shape, so that adding a field to it is a decision.
        using var document = JsonDocument.Parse(json);
        document.RootElement.EnumerateObject().Select(p => p.Name)
            .ShouldBe(["runId", "status", "startedAt", "finishedAt", "steps", "truncated", "endsAt", "diagram"]);
        document.RootElement.GetProperty("steps")[0].EnumerateObject().Select(p => p.Name)
            .ShouldBe(["name", "type", "kind", "status", "startedAt", "completedAt", "dueAt"]);
        timeline.Steps[0].Kind.ShouldBe("Ask user");
        timeline.Steps[0].Type.ShouldBe("Platform.AskUser");
        timeline.Steps[0].Name.ShouldBe("Editor decides"); // a name the author chose
        // A waiting step is due when its question is; a finished one has no due time. This run was bound to no record,
        // so it has no end, and a reader that names no caller is offered no diagram.
        waiting.Steps[0].DueAt.ShouldNotBeNull().ShouldBe((await RowAsync(task)).DueAt!.Value);
        (timeline.Steps[0].DueAt, timeline.EndsAt, timeline.Diagram).ShouldBe((null, null, false));
        (await TimelineAsync("no-such-run")).ShouldBeNull();
        (await TimelineAsync(run, Tenants.B)).ShouldBeNull();
    }

    [Fact]
    public async Task TheTimelineRouteNeedsARecordTheCallerMaySeeAndWhoseRunItIs()
    {
        var (run, _) = await StartAsync(AskOneUser("uma"));
        var records = new FakeRunRecords();
        records.Visible.Add(("content:post:42", run));
        records.Visible.Add(("content:post:43", "another-run"));
        records.Visible.Add(("rogue:post:42", run));
        await using var api = await StartApiAsync(records);

        var seen = await api.GetAsync($"runs/{run}/timeline?record=content:post:42", "viewer");
        seen.Status.ShouldBe(HttpStatusCode.OK, seen.Text);
        seen.Text.ShouldContain("Editor decides");
        seen.NoStore.ShouldBeTrue();

        foreach (var address in new[]
        {
            $"runs/{run}/timeline?record=content:post:43", // the record's run is another one
            $"runs/another-run/timeline?record=content:post:42", // the run is another record's
            $"runs/another-run/timeline?record=content:post:43", // the owner says yes, but there is no such run
            $"runs/{run}/timeline?record=content:post:7", // a record the caller may not see
            $"runs/{run}/timeline", $"runs/{run}/timeline?record=content", $"runs/{run}/timeline?record=content:post:..",
            $"runs/{run}/timeline?record=rogue:post:42" // a module that is not trusted to answer for a record
        })
            (await api.GetAsync(address, "viewer")).Status.ShouldBe(HttpStatusCode.NotFound, address);

        // The diagram: this host knows no grants and serves no Studio.
        seen.Text.ShouldContain("\"diagram\":false");
        records.Asked.ShouldNotContain("rogue:post:42");
        (await api.GetAsync($"runs/{run}/timeline?record=content:post:42", user: null)).Status
            .ShouldBe(HttpStatusCode.Unauthorized);
        (await api.GetAsync($"runs/{run}/timeline?record=content:post:42", "viewer", Tenants.B)).Status
            .ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("tenant", true, true)]
    [InlineData("tenant", false, false)] // Studio is not served
    [InlineData("press:a", true, false)] // a right for a press gives nothing while the press filter is off
    [InlineData(null, true, false)]
    public async Task TheTimelineOffersTheDiagramOnlyToAWorkflowRightHolderWhereStudioIsServed(
        string? scope, bool served, bool offered)
    {
        var (run, _) = await StartAsync(AskOneUser("uma"));
        var records = new FakeRunRecords();
        records.Visible.Add(("content:post:42", run));
        await using var api = await StartApiAsync(records, services =>
        {
            services.AddSingleton<IAccessScopes>(new Holder(scope));
            services.AddSingleton<IElsaStudio>(new Studio(served));
        });

        var seen = await api.GetAsync($"runs/{run}/timeline?record=content:post:42", "viewer");

        seen.Status.ShouldBe(HttpStatusCode.OK, seen.Text);
        seen.Text.ShouldContain(offered ? "\"diagram\":true" : "\"diagram\":false");
    }

    private sealed record Studio(bool Served) : IElsaStudio
    {
        public Task<bool> IsServedAsync(CancellationToken ct) => Task.FromResult(Served);
    }

    /// <summary>Holds every workflow permission in one scope, or in none.</summary>
    internal sealed record Holder(string? Scope) : IAccessScopes
    {
        public string? UserId => "viewer";
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult(Scope is not null);
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes,
            CancellationToken ct = default) => Task.FromResult(Scope is not null);
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Scope is null ? [] : [Scope]);
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task<bool> UserHasPermissionAsync(string userId, string permission,
            IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) => Task.FromResult(false);
    }

    // The run viewer

    [Fact]
    public void EveryRouteTheRunViewersTokenMayCallIsOneElsaHas()
    {
        var registered = _replica.Engine.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods
                .Select(method => ElsaViewerGate.Key(method, e.RoutePattern.RawText!)) ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        ElsaViewerGate.Routes.Where(route => !registered.Contains(route)).ShouldBeEmpty();
        registered.Count.ShouldBeGreaterThan(ElsaViewerGate.Routes.Count);
    }

    // The workflows

    private static Flowchart AskRole(string unit) => Ask(ask =>
    {
        ask.UnitId = new Input<string?>(unit);
        ask.RolePermission = new Input<string?>("content.review");
    }, fields: null);

    private static Flowchart AskOneUser(string user) =>
        Ask(ask => ask.UserId = new Input<string?>(user), fields:
            """{"type":"object","properties":{"note":{"type":"string","maxLength":200}},"required":["note"]}""");

    private static Flowchart Ask(Action<AskUser> change, string? fields)
    {
        var ask = new AskUser
        {
            Id = "ask",
            Name = "Editor decides",
            Title = new Input<string?>("Publish this story?"),
            TitleAr = new Input<string?>("نشر هذه المادة؟"),
            Choices = new Input<ICollection<string>>(new List<string> { "approve", "reject", "send-back" }),
            ChoiceLabels = new Input<string?>("""{"reject":{"en":"Reject","ar":"رفض","destructive":true}}"""),
            DueAfter = new Input<string?>("04:00:00")
        };
        if (fields is not null) ask.FieldsSchema = new Input<string?>(fields);
        change(ask);
        var approved = new WriteLine("approved-by-the-editor") { Id = "approved", Name = "Approved" };
        var rejected = new WriteLine("rejected") { Id = "rejected", Name = "Rejected" };
        return new Flowchart
        {
            Id = "root",
            Start = ask,
            Activities = { ask, approved, rejected },
            Connections =
            {
                new Connection(new Endpoint(ask, "approve"), new Endpoint(approved)),
                new Connection(new Endpoint(ask, "reject"), new Endpoint(rejected))
            }
        };
    }

    /// <summary>Publishes and starts the workflow; returns once it waits, with its task's id.</summary>
    private async Task<(string Run, string Task)> StartAsync(Flowchart flow)
    {
        await _replica.PublishAsync(Tenants.A, flow, Definition);
        var run = "run-" + Guid.NewGuid().ToString("N");
        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(run, ct);
            await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
            {
                WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(Definition, VersionOptions.Published)
            }, ct);
            return true;
        });
        var instance = await RunAsync(run);
        instance.SubStatus.ShouldBe(WorkflowSubStatus.Suspended,
            string.Join(" | ", instance.WorkflowState.Incidents.Select(i => i.Message)));
        var tasks = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking()
            .Where(t => t.WorkflowInstanceId == run).ToListAsync(Ct));
        return (run, tasks.ShouldHaveSingleItem().Id);
    }

    private Task<WorkflowInstance> RunAsync(string run) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
            (await services.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = run }, ct))!);

    private async Task FinishesAsync(string run)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while ((await RunAsync(run)).SubStatus != WorkflowSubStatus.Finished)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"{run} did not finish.");
            await Task.Delay(100, Ct);
        }
    }

    // The module's side

    private static JsonElement Note(string text) => JsonSerializer.SerializeToElement(new { note = text });

    private async Task<DecisionResult> WithServiceAsync(string tenant, Func<DecisionService, Task<DecisionResult>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(tenant);
        var service = new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
            _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance);
        return await work(service);
    }

    private Task<DecisionResult> GetAsync(string? user, string task, string tenant = Tenants.A) =>
        WithServiceAsync(tenant, service => service.GetAsync(tenant, user, task, Ct));

    private Task<DecisionResult> AnswerAsync(string? user, string task, string choice, JsonElement? fields,
        string tenant = Tenants.A) =>
        WithServiceAsync(tenant, service =>
            service.AnswerAsync(tenant, user, task, new DecisionAnswerRequest(choice) { Fields = fields }, Ct));

    private async Task<T> StoreAsync<T>(Func<DecisionStore, Task<T>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await work(scope.ServiceProvider.GetRequiredService<DecisionStore>());
    }

    private async Task<T> DatabaseAsync<T>(Func<WorkflowEventsDbContext, Task<T>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await work(scope.ServiceProvider.GetRequiredService<WorkflowEventsDbContext>());
    }

    private async Task<DecisionTaskRow> RowAsync(string task) => (await StoreAsync(store => store.FindAsync(task, Ct)))!;

    private Task<List<OutboxMessage>> OutboxAsync() =>
        DatabaseAsync(db => db.Set<OutboxMessage>().AsNoTracking().ToListAsync(Ct));

    /// <summary>The work items the module told of, as "My work" receives them.</summary>
    private async Task<List<WorkItemSnapshot>> WorkItemsAsync() =>
        (await OutboxAsync())
        .Select(m => JsonSerializer.Deserialize<IntegrationEnvelope>(m.Envelope, JsonSerializerOptions.Web)!)
        .Select(e => e.Data.GetProperty("item").Deserialize<WorkItemSnapshot>(JsonSerializerOptions.Web)!)
        .ToList();

    /// <summary>The row as the module stored it before it wrote units as the shifts do.</summary>
    private Task<int> StoredAsBeforeAsync(string task, string unit) =>
        DatabaseAsync(db => db.Set<DecisionTaskRow>().Where(t => t.Id == task)
            .ExecuteUpdateAsync(set => set.SetProperty(t => t.AssigneeUnitId, unit), Ct));

    private async Task UntilStateAsync(string task, DecisionTaskState state)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while ((await RowAsync(task)).State != state)
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"The task did not become {state}.");
            await Task.Delay(100, Ct);
        }
    }

    private Task SweepAsync(string? grace = null)
    {
        _replica.Settings["Elsa:Decisions:Grace"] = grace;
        return _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            await services.GetRequiredService<DecisionDelivery>().SweepAsync(ct);
            return true;
        });
    }

    private Task<RunTimeline?> TimelineAsync(string run, string tenant = Tenants.A) =>
        _replica.InTenantAsync(tenant, (services, ct) => services.GetRequiredService<RunTimelineReader>().ReadAsync(run, ct));

    // The module's own routes, over HTTP

    private async Task<Api> StartApiAsync(IRunRecordAccess records, Action<IServiceCollection>? more = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderUser>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(records);
        builder.Services.AddSingleton<IElsaRunner>(_replica.Engine);
        builder.Services.AddScoped<ITenantContext>(services =>
        {
            var tenant = new ScopeTenant();
            var named = services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>().HttpContext!
                .Request.Headers["X-Tenant"].ToString();
            tenant.Use(new Tenants().Find(named)!, "header");
            return tenant;
        });
        builder.Services.AddHttpContextAccessor();
        more?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        new RunTimelineEndpoints().AddRoutes(app);
        await app.StartAsync(Ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Api(app, new HttpClient { BaseAddress = new Uri(address + "/") });
    }

    internal sealed record Answer(HttpStatusCode Status, string Text, bool NoStore);

    internal sealed class Api(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public async Task<Answer> GetAsync(string address, string? user, string tenant = Tenants.A)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Add("X-Tenant", tenant);
            if (user is not null) request.Headers.Add("X-User", user);
            using var response = await client.SendAsync(request, Ct);
            return new Answer(response.StatusCode, await response.Content.ReadAsStringAsync(Ct),
                response.Headers.CacheControl?.NoStore == true);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
        }
    }

    internal sealed class HeaderUser(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Headers["X-User"].ToString() is { Length: > 0 } user
                ? AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user)], "test")), "test"))
                : AuthenticateResult.NoResult());
    }
}
