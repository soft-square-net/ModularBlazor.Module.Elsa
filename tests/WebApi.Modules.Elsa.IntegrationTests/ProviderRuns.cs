using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.AspNetCore.Http;
using Endpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// Providers: what the engine sends, to whom and as whom, and everything it refuses. The provider and the identity
/// service are faked; the engine, its API and its database are real.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed partial class ProviderRuns(PostgresServer postgres) : IAsyncLifetime
{
    private const string Definition = "leave-request";
    private const string Record = "leave:request:42";

    private readonly FakeProviders _providers = new();
    private readonly FakeGrants _grants = new();
    private Replica _replica = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, string?> Listed() => new()
    {
        ["Elsa:Providers:hr"] = FakeProviders.Module,
        ["Workflows:Domains:hr:ClientId"] = FakeProviders.DomainClient,
        ["Workflows:Domains:hr:ClientSecret"] = "test",
        ["Workflows:CatalogReader:ClientId"] = FakeProviders.CatalogClient,
        ["Workflows:CatalogReader:ClientSecret"] = "test",
        ["Elsa:ProviderPollInterval"] = "00:00:00.001",
        ["Elsa:ProviderRetryDelay"] = "00:00:01",
        ["Elsa:ProviderRecheckInterval"] = "00:10:00",
        ["Elsa:Decisions:RetryAfter"] = "00:00:00"
    };

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => _replica?.DisposeAsync() ?? ValueTask.CompletedTask;

    private async Task StartEngineAsync(Action<Dictionary<string, string?>>? change = null)
    {
        var settings = Listed();
        change?.Invoke(settings);
        _replica = await Replica.StartAsync(await postgres.NewDatabaseAsync(Ct), new FakePlatform(),
            new RecordingMessenger(), settings,
            configureServices: services => services.AddHttpClient("workflow-providers")
                .ConfigurePrimaryHttpMessageHandler(() => _providers),
            configureHost: services => services.AddSingleton<IGrantStore>(_grants));
        await SyncAsync();
    }

    private Task SyncAsync() => _replica.InTenantAsync(Tenants.A, async (services, ct) =>
    {
        await services.GetRequiredService<ProviderSync>().SyncAsync(ct);
        return true;
    });

    private Task NoticeAsync(string @event, string occurrence, string record = Record, string area = "unit:people",
        string? type = null) =>
        new WorkflowSignalHandler(_replica.Engine).HandleAsync(new IntegrationEnvelope(Guid.NewGuid(),
            type ?? WorkflowSignal.TypeOf(record.Split(':')[0]), Tenants.A, record, DateTimeOffset.UtcNow, "anything", "test",
            JsonSerializer.SerializeToElement(new WorkflowSignal(@event, 1, record, area, occurrence),
                JsonSerializerOptions.Web)), Ct);

    // Nothing for a module nobody listed

    [Fact]
    public async Task WithNothingListedNothingAtAllIsSent()
    {
        await StartEngineAsync(settings => settings.Remove("Elsa:Providers:hr"));

        await NoticeAsync("submitted", "o-1");

        _providers.Calls.ShouldBeEmpty();
        _providers.TokensAsked.ShouldBeEmpty();
        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnlistedProviderIsAskedNothingAndOfferedNowhere()
    {
        _providers.Definitions.Add(DefaultFile(await RootlessRemindAsync()));
        // Another module is listed, so the catalog is read; this one is only in it.
        await StartEngineAsync(settings => settings["Elsa:Providers:hr"] = "payroll");
        _providers.Submitted("o-1", Record, Definition);

        await NoticeAsync("submitted", "o-1");

        _providers.ModuleCalls.ShouldBeEmpty();
        _providers.TokensAsked.ShouldNotContain(FakeProviders.DomainClient);
        _providers.Calls.ShouldAllBe(c => c.Path == WorkflowProviderCatalog.Route && c.Client == FakeProviders.CatalogClient);
        (await DescriptorsAsync()).ShouldNotContain(t => IsOfAProvider(t));
        (await VersionsAsync("leave-default")).ShouldBeEmpty();
    }

    [Fact]
    public async Task ADomainWithoutAnIdentityGetsNothingAndNoOtherClientIsUsed()
    {
        await StartEngineAsync(settings => settings.Remove("Workflows:Domains:hr:ClientSecret"));
        _providers.Submitted("o-1", Record, Definition);

        var waits = await Should.ThrowAsync<PlatformUnavailableException>(() => NoticeAsync("submitted", "o-1"));

        waits.Message.ShouldContain("Domain listed but no identity");
        _providers.ModuleCalls.ShouldBeEmpty();
        _providers.TokensAsked.ShouldAllBe(c => c == FakeProviders.CatalogClient);
        (await _replica.InTenantAsync(Tenants.A, (services, _) =>
                Task.FromResult(services.GetRequiredService<ProviderDirectory>().Problems())))
            .ShouldContain(p => p.Contains("Domain listed but no identity: 'hr'"));
    }

    [Fact]
    public async Task TheNewsroomsClientIsNeverADomainsIdentity()
    {
        await StartEngineAsync(settings => settings["Workflows:Domains:hr:ClientId"] = "elsa-workflows");
        _providers.Submitted("o-1", Record, Definition);

        await Should.ThrowAsync<PlatformUnavailableException>(() => NoticeAsync("submitted", "o-1"));

        _providers.TokensAsked.ShouldNotContain("elsa-workflows");
        _providers.ModuleCalls.ShouldBeEmpty();
    }

    // The designer, without a restart

    [Fact]
    public async Task TheDesignerShowsAProvidersStepsAsSoonAsTheCatalogHasThem()
    {
        _providers.Active = false;
        await StartEngineAsync();
        (await DescriptorsAsync()).ShouldNotContain(t => IsOfAProvider(t));

        _providers.Active = true;
        await Task.Delay(20, Ct);

        // What Elsa Studio asks for when it loads.
        var types = await DescriptorsAsync();

        types.ShouldContain("SoftSquare.Providers.Actions.leave.approve");
        types.ShouldContain("SoftSquare.Providers.Actions.leave.remind");
        types.ShouldContain("SoftSquare.Providers.Signals.leave.withdrawn");
        types.ShouldNotContain("SoftSquare.Providers.Signals.leave.submitted"); // a start is not a step
        var approve = await DescriptorAsync("SoftSquare.Providers.Actions.leave.approve");
        var inputs = approve["inputs"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToList();
        inputs.ShouldContain("in:note");
        inputs.ShouldContain("in:paid.days");
        inputs.ShouldContain("DecisionStep");
        inputs.ShouldNotContain(i => i.Contains("url", StringComparison.OrdinalIgnoreCase) ||
                                     i.Contains("path", StringComparison.OrdinalIgnoreCase) ||
                                     i.Contains("record", StringComparison.OrdinalIgnoreCase) && i != "RecordVersion");
        approve["ports"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ShouldBe(["approved", "refused"]);
        (await DescriptorAsync("SoftSquare.Providers.Actions.leave.remind"))["inputs"]!.AsArray()
            .Select(i => i!["name"]!.GetValue<string>()).ShouldNotContain("DecisionStep");
    }

    [Fact]
    public async Task APressUserIsNotToldOfProviderSteps()
    {
        await StartEngineAsync(settings => settings[ElsaPressFilter.Setting] = "true");
        var press = new PressAccess(PressScope.From(["press:a"]), PressScope.From(["press:a"]), PressScope.From(["press:a"]));
        var tenant = new PressAccess(PressScope.From(["tenant"]), PressScope.From(["tenant"]), PressScope.From(["tenant"]));

        (await DescriptorsAsync(tenant)).ShouldContain("SoftSquare.Providers.Actions.leave.remind");
        var seen = await DescriptorsAsync(press);

        seen.ShouldContain("Elsa.WriteLine");
        seen.ShouldNotContain(t => IsOfAProvider(t));
        (await ApiAsync("GET", "/elsa/api/descriptors/activities/SoftSquare.Providers.Actions.leave.remind", null, press))
            .Status.ShouldBe(404);

        // Another domain's workflow and its runs are not there for a press either.
        (await SaveAsync(Definition, await RootlessRemindAsync(), tenant)).Status.ShouldBeInRange(200, 299);
        (await ApiAsync("GET", $"/elsa/api/workflow-definitions/by-definition-id/{Definition}", null, press))
            .Status.ShouldBe(404);
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        var run = (await _replica.InstancesAsync(Tenants.A)).ShouldHaveSingleItem();
        (await ApiAsync("GET", $"/elsa/api/workflow-instances/{run.Id}", null, press)).Status.ShouldBe(404);
        var list = await ApiAsync("GET", "/elsa/api/workflow-instances", null, press);
        list.Text.ShouldNotContain(run.Id);
        // And a press's author cannot make one.
        var made = await SaveAsync("press-flow", await RootlessRemindAsync(), press);
        made.Status.ShouldBeOneOf(400, 403);
        (await VersionsAsync("press-flow")).ShouldBeEmpty();
    }

    /// <summary>A step of a module; the two compiled base types are in every list, never offered.</summary>
    private static bool IsOfAProvider(string type) =>
        type.StartsWith(ProviderTypes.ActionPrefix) || type.StartsWith(ProviderTypes.SignalPrefix);

    // Notices

    [Fact]
    public async Task AConfirmedStartRunsTheModulesWorkflowAndItsCommandAsTheDomain()
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        _providers.Submitted("o-1", Record, Definition, area: "unit:people/hr");

        // The notice names another area; only the module's answer counts.
        await NoticeAsync("submitted", "o-1", area: "unit:elsewhere");

        var run = await FinishedAsync();
        run.Id.ShouldStartWith("wr");
        var calls = _providers.ModuleCalls;
        calls.Select(c => (c.Client, c.Tenant, c.Path)).ShouldBe(
        [
            (FakeProviders.DomainClient, Tenants.A, "/api/leave/workflow/requests/42/confirm-submitted"),
            (FakeProviders.DomainClient, Tenants.A, "/api/leave/workflow/requests/42/remind")
        ]);
        var command = _providers.Commands[0].Json;
        command.GetProperty("runId").GetString().ShouldBe(run.Id);
        command.GetProperty("record").GetString().ShouldBe(Record);
        command.GetProperty("area").GetString().ShouldBe("unit:people/hr");
        command.GetProperty("expectedVersion").GetInt64().ShouldBe(1); // from the confirmed payload
        var row = await DatabaseAsync(db => db.Set<RecordRunRow>().AsNoTracking().SingleAsync(Ct));
        (row.Domain, row.Module, row.RecordId, row.Area, row.RecordVersion).ShouldBe(("hr", "leave", "42", "unit:people/hr", 2L));
    }

    [Fact]
    public async Task ARepeatedNoticeStartsOneRun()
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        _providers.Submitted("o-1", Record, Definition);

        await NoticeAsync("submitted", "o-1");
        await NoticeAsync("submitted", "o-1");
        await Task.WhenAll(NoticeAsync("submitted", "o-1"), NoticeAsync("submitted", "o-1"));

        await FinishedAsync();
        (await _replica.InstancesAsync(Tenants.A)).Count.ShouldBe(1);
        _providers.Commands.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AForgedNoticeStartsNothing()
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());

        // The module raised no such occurrence.
        await NoticeAsync("submitted", "made-up");
        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
        _providers.Commands.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("content.workflow-signal.v1", "leave:request:42")] // another module's notice naming this one's record
    [InlineData("leave.workflow-signal.v1", "content:post:42")] // this one's notice naming another's record
    [InlineData("content.workflow-signal.v1", "content:post:42")] // a module nobody listed
    [InlineData("leave.other.v1", "leave:request:42")]
    public async Task ANoticeOfTheWrongModuleIsDroppedWithNothingSent(string type, string record)
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        _providers.Submitted("o-1", record, Definition);
        var before = _providers.Calls.Count(c => c.Path != WorkflowProviderCatalog.Route);

        await NoticeAsync("submitted", "o-1", record, type: type);

        _providers.Calls.Count(c => c.Path != WorkflowProviderCatalog.Route).ShouldBe(before);
        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("nr0123456789abcdef0123456789abcd", null, null)] // a newsroom run's id
    [InlineData("any-id", null, null)]
    [InlineData(null, "leave:request:43", null)] // another record than asked about
    [InlineData(null, null, "newsroom-flow")] // a workflow of another domain
    public async Task AConfirmationThatDoesNotFitStartsNothing(string? runId, string? record, string? definition)
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        await _replica.PublishAsync(Tenants.A, new WriteLine("newsroom"), "newsroom-flow");
        _providers.Occurrences["o-1"] = request => new WorkflowEventConfirmation(runId ?? request.RunId,
            record ?? Record, "unit:people", definition ?? Definition,
            JsonSerializer.SerializeToElement(new { reason = "x" }));

        await NoticeAsync("submitted", "o-1");

        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
        _providers.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task APayloadOutsideItsSchemaStartsNothing()
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        _providers.Submitted("o-1", Record, Definition, payload: new { reason = "x", admin = true });

        await NoticeAsync("submitted", "o-1");

        (await _replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASignalIsConfirmedForTheRunAndOnlyAConfirmedOneWakesIt()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Signal(), Remind()));
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);

        // Resuming the bookmark through Elsa is not a signal.
        await ResumeAllAsync(run.Id, ProviderSignalStimulus.BookmarkName);
        await NoticeAsync("withdrawn", "forged");
        await Task.Delay(1000, Ct);
        _providers.Commands.ShouldBeEmpty();
        (await _replica.InstancesAsync(Tenants.A))[0].SubStatus.ShouldBe(WorkflowSubStatus.Suspended);

        _providers.Withdrawn("o-2", Record);
        await NoticeAsync("withdrawn", "o-2");
        await NoticeAsync("withdrawn", "o-2");

        await FinishedAsync();
        _providers.Commands.Count.ShouldBe(1);
        _providers.ModuleCalls.Single(c => c.Path.EndsWith("/confirm-withdrawn") && c.Json.GetProperty("occurrence").GetString() == "o-2")
            .Json.GetProperty("runId").GetString().ShouldBe(run.Id);
    }

    [Fact]
    public async Task ASignalConfirmedWithAnotherRunOrAreaWakesNothing()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Signal(), Remind()));
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        _providers.Occurrences["o-2"] = _ => new WorkflowEventConfirmation("wr" + new string('0', 32), Record, "unit:people");
        _providers.Occurrences["o-3"] = request => new WorkflowEventConfirmation(request.RunId, Record, "unit:other");

        await NoticeAsync("withdrawn", "o-2");
        await NoticeAsync("withdrawn", "o-3");

        (await DatabaseAsync(db => db.Set<RunSignalRow>().CountAsync(Ct))).ShouldBe(0);
        _providers.Commands.ShouldBeEmpty();
    }

    // A provider that is gone

    [Fact]
    public async Task ARemovedProviderMakesTheRunWaitAndSayWhyAndNeverSkips()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind(), new WriteLine("after") { Id = "after" }));
        _providers.Occurrences["o-1"] = request =>
        {
            _providers.Active = false; // removed between the start and the command
            return new WorkflowEventConfirmation(request.RunId, Record, "unit:people", Definition,
                JsonSerializer.SerializeToElement(new { reason = "x", version = 1 }));
        };

        await Task.Delay(20, Ct);
        await NoticeAsync("submitted", "o-1");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        await Task.Delay(1200, Ct);
        await _replica.SweepAsync(Tenants.A);
        _providers.Commands.ShouldBeEmpty();
        (await JournalAsync(run.Id)).ShouldContain(m => m.Contains("is not an active workflow provider"));
        (await _replica.InstancesAsync(Tenants.A))[0].SubStatus.ShouldBe(WorkflowSubStatus.Suspended);
        // Not offered any more, but still known, so the workflow loads.
        await SyncAsync();
        (await DescriptorAsync("SoftSquare.Providers.Actions.leave.remind"))["isBrowsable"]!.GetValue<bool>().ShouldBeFalse();

        _providers.Active = true;
        await SweepUntilFinishedAsync();
        _providers.Commands.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, null)]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(HttpStatusCode.Forbidden, WorkflowRefusal.Caller)]
    [InlineData(HttpStatusCode.Conflict, "version")]
    public async Task ARefusalThatMayPassIsTriedAgainWithTheSameCommand(HttpStatusCode status, string? code)
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        var tries = 0;
        _providers.Command = (envelope, _) => ++tries == 1
            ? (status, new { code })
            : (HttpStatusCode.OK, new WorkflowCommandResponse("done", envelope.ExpectedVersion + 1));
        _providers.Submitted("o-1", Record, Definition);

        await NoticeAsync("submitted", "o-1");
        await SweepUntilFinishedAsync();

        _providers.Commands.Count.ShouldBe(2);
        _providers.Commands[1].Body.ShouldBe(_providers.Commands[0].Body);
    }

    [Fact]
    public async Task ARefusalThatCannotPassFaultsTheRun()
    {
        await StartEngineAsync();
        await PublishAsync(await RootlessRemindAsync());
        _providers.Command = (_, _) => (HttpStatusCode.Forbidden, new { code = WorkflowRefusal.Record });
        _providers.Submitted("o-1", Record, Definition);

        await NoticeAsync("submitted", "o-1");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("refused action 'remind'"));
    }

    // Decisions

    [Fact]
    public async Task AnActionCarriesTheAnswerOfItsAskStepAndNoOtherPersons()
    {
        await StartEngineAsync();
        await PublishAsync(Decided());
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        var task = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));
        // The engine says, in its own words, where the answer goes.
        task.ReadQuestion().Messages!["en"].ShouldContain("is sent to module 'leave' as your decision");
        task.ReadQuestion().Messages!["ar"].ShouldContain(Record);

        (await AnswerAsync("maya", task.Id, "approve")).Status.ShouldBe(200);
        await SweepUntilFinishedAsync();

        var command = _providers.Commands.ShouldHaveSingleItem().Json;
        command.GetProperty("decision").GetProperty("userId").GetString().ShouldBe("maya");
        command.GetProperty("decision").GetProperty("taskId").GetString().ShouldBe(task.Id);
        command.GetProperty("input").GetProperty("note").GetString().ShouldBe("agreed");
        command.GetProperty("input").GetProperty("paid_days").GetInt64().ShouldBe(3);
        (await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct))).UsedOutcome
            .ShouldBe(command.GetProperty("commandId").GetString());
    }

    // The fields the person answered reach the action's input

    [Fact]
    public async Task ATypedAnswerReachesTheActionAsItsInputOfTheSameName()
    {
        var command = await RejectAsync(askFields: Reason, answer: new { reason = "not enough cover", comment = "see HR" });
        command.GetProperty("input").GetProperty("reason").GetString().ShouldBe("not enough cover");
        command.GetProperty("input").GetProperty("comment").GetString().ShouldBe("see HR");
        command.GetProperty("decision").GetProperty("userId").GetString().ShouldBe("maya");
    }

    [Fact]
    public async Task AValueTheWorkflowWritesWinsOverTheAnswer()
    {
        var command = await RejectAsync(askFields: Reason, answer: new { reason = "typed", comment = "typed" },
            written: new Input<string?>("written"));
        command.GetProperty("input").GetProperty("reason").GetString().ShouldBe("written");
        command.GetProperty("input").GetProperty("comment").GetString().ShouldBe("typed");
    }

    [Fact]
    public async Task AnAnswerWithoutAnOptionalFieldLeavesItOutOfTheInput()
    {
        var command = await RejectAsync(askFields: Reason, answer: new { reason = "no cover" });
        var input = command.GetProperty("input");
        input.GetProperty("reason").GetString().ShouldBe("no cover");
        input.TryGetProperty("comment", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task WithNoAnsweredFieldAndNoWrittenValueARequiredInputIsStillRefusedAtPublish()
    {
        await StartEngineAsync();
        // The question asks for no fields, and the step writes nothing: nothing can fill the required reason.
        (await PublishErrorsAsync(RejectFlow(fields: null, written: null))).ShouldContain(e => e.Contains("'reason' is required"));
        // The question asks for another field only: still nothing.
        (await PublishErrorsAsync(RejectFlow("""{"type":"object","properties":{"comment":{"type":"string"}}}""", null)))
            .ShouldContain(e => e.Contains("'reason' is required"));
    }

    [Fact]
    public async Task AnAnswerThatLeavesOutAnOptionalAskedFieldSendsNoReasonAndIsRefusedByTheAction()
    {
        // The question asks for the reason, the person gives none: the schema's own check refuses the command.
        await StartEngineAsync();
        await PublishAsync(RejectFlow(Reason, null));
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        var task = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));
        await using (var scope = _replica.Host.CreateTenantScope(Tenants.A))
        {
            var service = new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
                _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance);
            await service.AnswerAsync(Tenants.A, "maya", task.Id,
                new DecisionAnswerRequest("reject") { Fields = JsonSerializer.SerializeToElement(new { comment = "x" }) }, Ct);
        }

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("does not fit") && i.Message.Contains("reason"));
        _providers.Commands.ShouldBeEmpty();
    }

    private const string Reason =
        """{"type":"object","properties":{"reason":{"type":"string"},"comment":{"type":"string"}}}""";

    private async Task<JsonElement> RejectAsync(string askFields, object answer, Input<string?>? written = null)
    {
        await StartEngineAsync();
        await PublishAsync(RejectFlow(askFields, written));
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        var task = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));
        await using (var scope = _replica.Host.CreateTenantScope(Tenants.A))
        {
            var service = new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
                _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance);
            (await service.AnswerAsync(Tenants.A, "maya", task.Id,
                new DecisionAnswerRequest("reject") { Fields = JsonSerializer.SerializeToElement(answer) }, Ct))
                .Status.ShouldBe(200);
        }

        await SweepUntilFinishedAsync();
        return _providers.Commands.ShouldHaveSingleItem().Json;
    }

    private static Flowchart RejectFlow(string? fields, Input<string?>? written)
    {
        var ask = Ask();
        if (fields is not null) ask.FieldsSchema = new Input<string?>(fields);
        var reject = new ProviderAction
        {
            Id = "reject-step", Type = ProviderTypes.Action(FakeProviders.Module, "reject"), Version = 1,
            DecisionStep = new Input<string?>("ask"), DecisionChoice = new Input<string?>("reject")
        };
        if (written is not null) reject.SyntheticProperties["in:reason"] = written;
        return new Flowchart
        {
            Id = "root", Start = ask, Activities = { ask, reject },
            Connections = { new Connection(new Endpoint(ask, "reject"), new Endpoint(reject)) }
        };
    }

    // The version that was asked about

    [Fact]
    public async Task AnAnswerActsOnTheVersionItWasAskedAbout()
    {
        await StartEngineAsync();
        await PublishAsync(Decided());
        var task = await RecordAskedAsync();
        (task.AskedOfRecord, task.RecordVersion).ShouldBe((true, 1L));

        await ChangedAsync(2); // the record changes while the question is open
        await AnswerAsync("maya", task.Id, "approve");
        await SweepUntilFinishedAsync();

        // The module is told which version was decided on, so that it can refuse to apply it to another.
        _providers.Commands.ShouldHaveSingleItem().Json.GetProperty("expectedVersion").GetInt64().ShouldBe(1);
    }

    [Fact]
    public async Task AQuestionAskedAfterAChangeIsAboutTheNewVersion()
    {
        await StartEngineAsync();
        var remind = Remind(); // the module answers with version 2
        var ask = Ask();
        var approve = Approve("approve-step");
        await PublishAsync(new Flowchart
        {
            Id = "root", Start = remind, Activities = { remind, ask, approve },
            Connections =
            {
                new Connection(new Endpoint(remind, "done"), new Endpoint(ask)),
                new Connection(new Endpoint(ask, "approve"), new Endpoint(approve))
            }
        });
        var task = await RecordAskedAsync();
        task.RecordVersion.ShouldBe(2);

        await AnswerAsync("maya", task.Id, "approve");
        await SweepUntilFinishedAsync();

        _providers.Commands[^1].Json.GetProperty("expectedVersion").GetInt64().ShouldBe(2);
    }

    [Fact]
    public async Task AWrittenExpectedVersionCannotReplaceTheOneAskedAbout()
    {
        await StartEngineAsync();
        var ask = Ask();
        var approve = Approve("approve-step");
        approve.ExpectedVersion = new Input<string?>("2");
        await PublishAsync(new Flowchart
        {
            Id = "root", Start = ask, Activities = { ask, approve },
            Connections = { new Connection(new Endpoint(ask, "approve"), new Endpoint(approve)) }
        });
        var task = await RecordAskedAsync();

        await AnswerAsync("maya", task.Id, "approve");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("leave Expected version of this step empty"));
        _providers.Commands.ShouldBeEmpty();
        (await TaskAsync()).UsedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AnAnswerAboutAnUnknownVersionIsNotSent()
    {
        await StartEngineAsync();
        await PublishAsync(Decided());
        var task = await RecordAskedAsync(payload: new { reason = "holiday" });
        (task.AskedOfRecord, task.RecordVersion).ShouldBe((true, null));

        await ChangedAsync(2); // a version learned later is not what the person was asked about
        await AnswerAsync("maya", task.Id, "approve");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("had not said which version"));
        _providers.Commands.ShouldBeEmpty();
        (await TaskAsync()).UsedAt.ShouldBeNull();
    }

    [Fact]
    public async Task AQuestionStoredBeforeTheVersionWasKeptIsCarriedOutAsBefore()
    {
        await StartEngineAsync();
        await PublishAsync(Decided());
        var task = await RecordAskedAsync();
        // As the database upgrade leaves a question that was open.
        await DatabaseAsync(db => db.Set<DecisionTaskRow>().ExecuteUpdateAsync(rows => rows
            .SetProperty(t => t.AskedOfRecord, false).SetProperty(t => t.RecordVersion, (long?)null), Ct));

        await ChangedAsync(2);
        await AnswerAsync("maya", task.Id, "approve");
        await SweepUntilFinishedAsync();

        _providers.Commands.ShouldHaveSingleItem().Json.GetProperty("expectedVersion").GetInt64().ShouldBe(2);
    }

    /// <summary>Starts the run of a record and waits for its question.</summary>
    private async Task<DecisionTaskRow> RecordAskedAsync(object? payload = null)
    {
        _providers.Submitted("o-1", Record, Definition, payload: payload);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        return await TaskAsync();
    }

    /// <summary>The module tells of a new version, and the engine has taken it.</summary>
    private async Task ChangedAsync(long version)
    {
        _providers.Changed("o-changed", Record, version);
        await NoticeAsync("changed", "o-changed");
        (await DatabaseAsync(db => db.Set<RecordRunRow>().AsNoTracking().SingleAsync(Ct))).RecordVersion.ShouldBe(version);
    }

    [Fact]
    public async Task AnAnswerWithAnotherChoiceDecidesNothing()
    {
        await StartEngineAsync();
        // Both outcomes of the question lead to the command, which wants "approve".
        await PublishAsync(Decided(rejectAlsoCommands: true));
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        var task = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));

        await AnswerAsync("maya", task.Id, "reject");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("was not answered 'approve'"));
        _providers.Commands.ShouldBeEmpty();
    }

    [Fact]
    public async Task OneAnswerIsSentWithOneCommandOnly()
    {
        await StartEngineAsync();
        var first = Approve("first");
        var second = Approve("second");
        var ask = Ask();
        await PublishAsync(new Flowchart
        {
            Id = "root", Start = ask, Activities = { ask, first, second },
            Connections =
            {
                new Connection(new Endpoint(ask, "approve"), new Endpoint(first)),
                new Connection(new Endpoint(first, "approved"), new Endpoint(second))
            }
        });
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        var task = await DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));

        await AnswerAsync("maya", task.Id, "approve");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        run.WorkflowState.Incidents.ShouldContain(i => i.Message.Contains("already used"));
        _providers.Commands.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, null, "carries out a person's decision")]
    [InlineData("ask", null, "needs both")]
    [InlineData("nobody", "approve", "not exactly one Ask user step")]
    [InlineData("ask", "maybe", "has no choice 'maybe'")]
    public async Task ADecisionThatNoQuestionGivesIsRefusedAtPublish(string? step, string? choice, string why)
    {
        await StartEngineAsync();
        var action = Approve("approve-step");
        action.DecisionStep = step is null ? null! : new Input<string?>(step);
        action.DecisionChoice = choice is null ? null! : new Input<string?>(choice);

        var errors = await PublishErrorsAsync(Chain(Ask(), action, outcome: "approve"));

        errors.ShouldContain(e => e.Contains(why));
    }

    [Fact]
    public async Task APublishWithAMissingInputOrAnUnusableProviderIsRefused()
    {
        await StartEngineAsync();
        var action = Approve("approve-step");
        action.SyntheticProperties.Remove("in:note");
        (await PublishErrorsAsync(Chain(Ask(), action, outcome: "approve"))).ShouldContain(e => e.Contains("'note' is required"));

        _providers.Active = false;
        await Task.Delay(20, Ct);
        (await PublishErrorsAsync(Chain(Remind()))).ShouldContain(e => e.Contains("not an active workflow provider"));
    }

    // One definition, one domain

    [Fact]
    public async Task ADefinitionKeepsOneDomainAlsoForATenantWideAuthor()
    {
        await StartEngineAsync();

        // A newsroom step beside an hr step.
        var mixed = await SaveAsync("mixed-flow", await SerializeAsync(Chain(Remind(),
            new Infrastructure.Newsroom.Activities.WaitForRefiling { Id = "wait" })), null);
        mixed.Status.ShouldBe(400, mixed.Text);
        mixed.Text.ShouldContain("may not use");

        // A domain the steps are not of.
        var stated = await SaveAsync("stated-flow", await SerializeAsync(Chain(Remind())), null, domain: "finance");
        stated.Status.ShouldBe(400, stated.Text);

        // The newsroom's, said, with an hr step.
        (await SaveAsync("news-flow", await SerializeAsync(Chain(Remind())), null, domain: "newsroom")).Status.ShouldBe(400);

        // A step nobody declared.
        var unknown = await SaveAsync("unknown-flow",
            """{"type":"SoftSquare.Providers.Actions.payroll.pay","version":1,"id":"x"}""", null);
        unknown.Status.ShouldBe(400, unknown.Text);

        // A step with no module.
        (await SaveAsync("base-flow", """{"type":"SoftSquare.Providers.ProviderAction","version":1,"id":"x"}""", null))
            .Status.ShouldBe(400);

        var good = await SaveAsync(Definition, await SerializeAsync(Chain(Remind())), null);
        good.Status.ShouldBeInRange(200, 299, good.Text);
        (await VersionsAsync(Definition)).ShouldAllBe(v => v.CustomProperties[WorkflowDomains.Property].ToString() == "hr");

        // It stays hr's: a later version may not become the newsroom's.
        var turned = await SaveAsync(Definition, await SerializeAsync(
            new Infrastructure.Newsroom.Activities.WaitForRefiling { Id = "wait" }), null);
        turned.Status.ShouldBe(400, turned.Text);
        foreach (var id in new[] { "mixed-flow", "stated-flow", "news-flow", "unknown-flow", "base-flow" })
            (await VersionsAsync(id)).ShouldBeEmpty();
    }

    [Fact]
    public async Task ANewsroomDefinitionIsSavedAsBefore()
    {
        await StartEngineAsync();

        await _replica.PublishAsync(Tenants.A, new WriteLine("news"), "newsroom-flow");

        (await VersionsAsync("newsroom-flow")).ShouldHaveSingleItem().CustomProperties.ShouldNotContainKey(WorkflowDomains.Property);
    }

    [Fact]
    public async Task AProvidersStepFaultsOutsideARecordsRun()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));

        (await ApiAsync("POST", $"/elsa/api/workflow-definitions/{Definition}/execute", "{}", null)).Status.ShouldBeInRange(200, 299);

        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Faulted);
        _providers.ModuleCalls.ShouldBeEmpty();
    }

    // Default workflows

    [Fact]
    public async Task AProvidersDefaultWorkflowIsImportedReadOnlyAndNeverChanges()
    {
        _providers.Active = false;
        await StartEngineAsync();
        _providers.Active = true;
        await Task.Delay(20, Ct);
        await SyncAsync(); // the steps are known now, so the file below can be written with the engine's serializer
        var root = await RootlessRemindAsync();
        _providers.Definitions.Add(DefaultFile(root));
        await Task.Delay(20, Ct);

        await SyncAsync();
        await SyncAsync();

        var imported = (await VersionsAsync("leave-default")).ShouldHaveSingleItem();
        imported.IsPublished.ShouldBeTrue();
        imported.IsReadonly.ShouldBeTrue();
        imported.CustomProperties[WorkflowDomains.Property].ToString().ShouldBe("hr");

        // Read-only through the API, and not to be taken over or forged.
        var changed = await SaveAsync("leave-default", await SerializeAsync(new WriteLine("changed")), null);
        changed.Status.ShouldBeOneOf(400, 403);
        (await ApiAsync("DELETE", "/elsa/api/workflow-definitions/leave-default", null, null)).Status.ShouldBeOneOf(400, 403);
        (await ApiAsync("POST", "/elsa/api/workflow-definitions/leave-default/retract", "{}", null))
            .Status.ShouldBeOneOf(400, 403);
        var forged = await SaveAsync("forged-flow", await SerializeAsync(new WriteLine("x")), null,
            properties: new JsonObject { [WorkflowDomains.ProviderProperty] = "leave" });
        forged.Status.ShouldBe(400, forged.Text);

        // The same version with other content is refused; the stored one stays.
        _providers.Definitions[0] = DefaultFile(await SerializeAsync(new WriteLine("other")));
        await Task.Delay(20, Ct);
        await SyncAsync();
        (await VersionsAsync("leave-default")).ShouldHaveSingleItem().StringData.ShouldBe(imported.StringData);
    }

    [Theory]
    [InlineData("payroll-default", null)] // not the module's id
    [InlineData("content-workflow", null)] // the engine's own
    [InlineData("leave-news", "SoftSquare.Newsroom.WaitForRefiling")]
    [InlineData("leave-web", "Elsa.HttpRequest")]
    [InlineData("leave-other", "Elsa.PublishEvent")]
    public async Task ADefaultWorkflowOutsideTheRulesIsNotImported(string definitionId, string? type)
    {
        await StartEngineAsync();
        var root = type is null
            ? await SerializeAsync(new WriteLine("x"))
            : $$"""{"type":"{{type}}","version":1,"id":"x"}""";
        // A step of its own domain beside it, so that only the other step is what is wrong.
        _providers.Definitions.Add(new WorkflowDefinitionFile($"Workflows/{definitionId}.v1.json", JsonDocument.Parse(
            $$$"""{"definitionId":"{{{definitionId}}}","version":1,"name":"n","root":{{{root}}}}""").RootElement.Clone()));
        await Task.Delay(20, Ct);

        await SyncAsync();

        (await VersionsAsync(definitionId)).Where(v => WorkflowDomains.ProviderOf(v) is not null).ShouldBeEmpty();
    }

    // The workflows

    private static ProviderAction Remind() => new()
    {
        Id = "remind", Type = ProviderTypes.Action(FakeProviders.Module, "remind"), Version = 1
    };

    private static ProviderSignalWait Signal() => new()
    {
        Id = "withdrawn", Type = ProviderTypes.Signal(FakeProviders.Module, "withdrawn"), Version = 1
    };

    private static ProviderAction Approve(string id)
    {
        var action = new ProviderAction
        {
            Id = id, Type = ProviderTypes.Action(FakeProviders.Module, "approve"), Version = 1,
            DecisionStep = new Input<string?>("ask"), DecisionChoice = new Input<string?>("approve")
        };
        action.SyntheticProperties["in:note"] = new Input<string?>("agreed");
        action.SyntheticProperties["in:paid.days"] = new Input<string?>("3");
        return action;
    }

    private static AskUser Ask() => new()
    {
        Id = "ask", Name = "Manager decides", UserId = new Input<string?>("maya"),
        Title = new Input<string?>("Approve the leave?"),
        Choices = new Input<ICollection<string>>(new List<string> { "approve", "reject" })
    };

    private static Flowchart Decided(bool rejectAlsoCommands = false)
    {
        var ask = Ask();
        var approve = Approve("approve-step");
        var flow = new Flowchart
        {
            Id = "root", Start = ask, Activities = { ask, approve },
            Connections = { new Connection(new Endpoint(ask, "approve"), new Endpoint(approve)) }
        };
        if (rejectAlsoCommands) flow.Connections.Add(new Connection(new Endpoint(ask, "reject"), new Endpoint(approve)));
        return flow;
    }

    private static Flowchart Chain(IActivity first, IActivity? second = null, string? outcome = null)
    {
        var flow = new Flowchart { Id = "root", Start = first, Activities = { first } };
        if (second is null) return flow;
        flow.Activities.Add(second);
        flow.Connections.Add(new Connection(new Endpoint(first, outcome ?? (first is ProviderAction ? "done" : "Done")),
            new Endpoint(second)));
        return flow;
    }

    private Task<string> RootlessRemindAsync() =>
        _replica is null
            ? Task.FromResult("""{"type":"SoftSquare.Providers.Actions.leave.remind","version":1,"id":"remind"}""")
            : SerializeAsync(Remind());

    private static WorkflowDefinitionFile DefaultFile(string root) => new("Workflows/leave-default.v1.json",
        JsonDocument.Parse($$$"""{"definitionId":"leave-default","version":1,"name":"Leave","root":{{{root}}}}""")
            .RootElement.Clone());

    private Task<string> SerializeAsync(IActivity activity) => _replica.InTenantAsync(Tenants.A,
        (services, _) => Task.FromResult(services.GetRequiredService<IActivitySerializer>().Serialize(activity)));

    private async Task PublishAsync(Flowchart flow) => await _replica.PublishAsync(Tenants.A, flow, Definition);

    private async Task PublishAsync(string root)
    {
        var saved = await SaveAsync(Definition, root, null);
        saved.Status.ShouldBeInRange(200, 299, saved.Text);
    }

    private Task<List<string>> PublishErrorsAsync(Flowchart flow) => _replica.InTenantAsync(Tenants.A, async (services, ct) =>
    {
        var publisher = services.GetRequiredService<IWorkflowDefinitionPublisher>();
        var definition = await publisher.NewAsync(cancellationToken: ct);
        definition.DefinitionId = "refused-flow";
        definition.Name = "refused-flow";
        definition.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
        definition.StringData = services.GetRequiredService<IActivitySerializer>().Serialize(flow);
        var result = await publisher.PublishAsync(definition, ct);
        result.Succeeded.ShouldBeFalse();
        return result.ValidationErrors.Select(e => e.Message).ToList();
    });

    // Elsa's API, as the module's pipeline serves it after the host let the caller in

    private sealed record Answer(int Status, string Text)
    {
        public JsonNode Json => JsonNode.Parse(Text)!;
    }

    private sealed class TenantOfRequest : ITenantContext
    {
        public TenantInfo? Tenant => new(Tenants.A, Tenants.A, TenantStatus.Active, [], "server", "db");
        public string? ResolvedBy => "claim";
    }

    private async Task<Answer> ApiAsync(string method, string address, string? json, PressAccess? access)
    {
        await using var host = new ServiceCollection().AddLogging().AddSingleton<ITenantContext, TenantOfRequest>()
            .BuildServiceProvider();
        await using var scope = host.CreateAsyncScope();
        var parts = address.Split('?', 2);
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user")], "test"));
        context.Request.Method = method;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("elsa.test");
        context.Request.Path = parts[0];
        if (parts.Length == 2) context.Request.QueryString = new QueryString("?" + parts[1]);
        if (access is not null) context.Items[PressAccess.Item] = access;
        if (json is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = bytes.Length;
        }

        var body = new MemoryStream();
        context.Response.Body = body;
        await _replica.Engine.InvokeAsync(context);
        return new Answer(context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()));
    }

    private Task<Answer> SaveAsync(string definitionId, string root, PressAccess? access, string? domain = null,
        JsonObject? properties = null)
    {
        var model = new JsonObject
        {
            ["definitionId"] = definitionId, ["name"] = definitionId, ["root"] = JsonNode.Parse(root)
        };
        if (domain is not null) (properties ??= [])[WorkflowDomains.Property] = domain;
        if (properties is not null) model["customProperties"] = properties;
        return ApiAsync("POST", "/elsa/api/workflow-definitions",
            new JsonObject { ["model"] = model, ["publish"] = true }.ToJsonString(), access);
    }

    private async Task<JsonArray> ActivityListAsync(PressAccess? access)
    {
        var answer = await ApiAsync("GET", "/elsa/api/descriptors/activities?refresh=true", null, access);
        answer.Status.ShouldBe(200, answer.Text);
        return answer.Json["items"]!.AsArray();
    }

    private async Task<List<string>> DescriptorsAsync(PressAccess? access = null) =>
        (await ActivityListAsync(access)).Select(i => i!["typeName"]!.GetValue<string>()).ToList();

    private async Task<JsonNode> DescriptorAsync(string type) =>
        (await ActivityListAsync(null)).Single(i => i!["typeName"]!.GetValue<string>() == type)!;

    // The runs

    private Task<List<WorkflowDefinition>> VersionsAsync(string definitionId) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) => (await services
            .GetRequiredService<IWorkflowDefinitionStore>()
            .FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = definitionId }, ct)).ToList());

    private Task<WorkflowInstance> FinishedAsync() => _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Finished);

    private async Task SweepUntilFinishedAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var run = (await _replica.InstancesAsync(Tenants.A)).ShouldHaveSingleItem();
            if (run.SubStatus == WorkflowSubStatus.Finished) return;
            if (DateTime.UtcNow > until)
                throw new TimeoutException($"{run.SubStatus}: " +
                    string.Join('|', run.WorkflowState.Incidents.Select(i => i.Message)));
            await Task.Delay(500, Ct);
            await _replica.SweepAsync(Tenants.A);
        }
    }

    private Task ResumeAllAsync(string run, string bookmarkName) => _replica.InTenantAsync(Tenants.A, async (services, ct) =>
    {
        var bookmarks = await services.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = run, Name = bookmarkName }, ct);
        var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(run, ct);
        foreach (var bookmark in bookmarks.ToList())
            await client.RunInstanceAsync(new global::Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest
            {
                BookmarkId = bookmark.Id
            }, ct);
        return true;
    });

    private Task<List<string>> JournalAsync(string run) => _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        (await services.GetRequiredService<IWorkflowExecutionLogStore>().FindManyAsync(
            new WorkflowExecutionLogRecordFilter { WorkflowInstanceId = run },
            PageArgs.FromPage(0, 500), ct)).Items.Select(r => r.Message ?? "").ToList());

    private async Task<T> DatabaseAsync<T>(Func<WorkflowEventsDbContext, Task<T>> work)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await work(scope.ServiceProvider.GetRequiredService<WorkflowEventsDbContext>());
    }

    private async Task<DecisionResult> AnswerAsync(string user, string task, string choice)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        var service = new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
            _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance);
        return await service.AnswerAsync(Tenants.A, user, task, new DecisionAnswerRequest(choice), Ct);
    }
}
