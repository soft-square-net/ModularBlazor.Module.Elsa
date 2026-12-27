using System.Net;
using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// Workflow problems: stuck or failed work of a record is stored, the named contacts get one item each, and nobody else
/// sees anything.
/// </summary>
public sealed partial class ProviderRuns
{
    private const string Contact = "olive";

    // A step the module will not take

    [Fact]
    public async Task AStepStuckOnAConflictIsAProblemOnlyOnceItHasLasted()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.Conflict, new { title = "The request changed: secret words" });
        await NameAsync(Contact);
        await StuckRunAsync();

        await SweepProblemsAsync(after: "01:00:00");
        (await RaisedAsync()).ShouldBeEmpty(); // watched, and shown to nobody yet
        (await ItemsAsync()).ShouldBeEmpty();

        await SweepProblemsAsync(after: "00:00:00");
        await SweepProblemsAsync(after: "00:00:00");

        var problem = (await RaisedAsync()).ShouldHaveSingleItem();
        (problem.Kind, problem.Reason, problem.Record, problem.Module, problem.WorkflowName, problem.ClosedAt)
            .ShouldBe(("waiting", "record-conflict", Record, "leave", Definition, null));
        // One item for the one contact, however often the step tried and the sweep looked.
        var item = (await ItemsAsync()).ShouldHaveSingleItem();
        item.Type.ShouldBe("elsa.work-item-assigned.v1");
        item.Subject.ShouldBe($"elsa:workflow-problem:{problem.Id}~{Contact}");
        // Nothing the module said is kept or sent.
        item.Data.GetRawText().ShouldNotContain("secret words");
        JsonSerializer.Serialize(problem).ShouldNotContain("secret words");
    }

    [Theory]
    [InlineData("refused", "module-refused")]
    [InlineData("undeclared", "module-answer-unknown")]
    [InlineData("removed", "module-unavailable")]
    public async Task AnAbnormalWaitSaysWhy(string how, string reason)
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (envelope, _) =>
        {
            if (how == "removed") _providers.Active = false;
            return how == "undeclared"
                ? (HttpStatusCode.OK, new { outcome = "something-else", version = 2 })
                : (HttpStatusCode.ServiceUnavailable, new { title = "down" });
        };
        await StuckRunAsync();

        await UntilAsync(async () =>
        {
            await SweepProblemsAsync(after: "00:00:00");
            return (await RaisedAsync()) is [var one] && one.Reason == reason;
        }, reason);
    }

    [Fact]
    public async Task AProblemClosesItselfWhenTheStepGoesOnAndSoDoesTheItem()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        var healthy = _providers.Command;
        _providers.Command = (_, _) => (HttpStatusCode.Conflict, new { title = "changed" });
        await NameAsync(Contact);
        await StuckRunAsync();
        await SweepProblemsAsync(after: "00:00:00");
        var problem = (await RaisedAsync()).ShouldHaveSingleItem();

        _providers.Command = healthy;
        await SweepUntilFinishedAsync();
        await SweepProblemsAsync(after: "00:00:00");

        (await ProblemsAsync()).ShouldHaveSingleItem().ClosedAt.ShouldNotBeNull();
        var items = await ItemsAsync();
        items.Select(i => i.Type).ShouldBe(["elsa.work-item-assigned.v1", "elsa.work-item-state-changed.v1"]);
        items[1].Data.GetProperty("item").GetProperty("state").GetString().ShouldBe("closed");
        (await AsCallerAsync(Contact, null, s => s.GetAsync(problem.Id, Ct))).Value!.ClosedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task AShortWaitLeavesNothingBehind()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        var healthy = _providers.Command;
        _providers.Command = (_, _) => (HttpStatusCode.ServiceUnavailable, new { title = "restarting" });
        await StuckRunAsync();
        await UntilAsync(async () => (await ProblemsAsync()).Count == 1, "the watched wait");

        _providers.Command = healthy;
        await SweepUntilFinishedAsync();

        (await ProblemsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelledRunIsStuckNoLonger()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.Conflict, new { title = "changed" });
        var run = await StuckRunAsync();
        await SweepProblemsAsync(after: "00:00:00");
        (await RaisedAsync()).ShouldHaveSingleItem();

        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            await (await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(run, ct)).CancelAsync(ct);
            return true;
        });
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Cancelled);
        await SweepProblemsAsync(after: "00:00:00");

        (await ProblemsAsync()).ShouldAllBe(p => p.ClosedAt != null);
    }

    // Normal waiting

    [Fact]
    public async Task WaitingForAPersonOrForTheModulesSignalIsNoProblem()
    {
        await StartEngineAsync();
        await PublishAsync(Decided());
        await RecordAskedAsync();
        await SweepProblemsAsync(after: "00:00:00");
        (await ProblemsAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task WaitingForASignalThatHasNotComeIsNoProblem()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Signal()));
        await StuckRunAsync();
        await SweepProblemsAsync(after: "00:00:00");
        (await ProblemsAsync()).ShouldBeEmpty();
    }

    // A step that failed for good

    [Fact]
    public async Task AFailedRunIsAProblemAtOnceUntilSomeoneHandlesIt()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.BadRequest, new { title = "never: secret words" });
        await NameAsync(Contact);
        await StuckRunAsync(WorkflowSubStatus.Faulted);

        await SweepProblemsAsync(after: "01:00:00");
        await SweepProblemsAsync(after: "01:00:00");

        var problem = (await RaisedAsync()).ShouldHaveSingleItem();
        (problem.Kind, problem.Reason, problem.ClosedAt).ShouldBe(("failed", "step-failed", null));
        (await ItemsAsync()).ShouldHaveSingleItem().Data.GetRawText().ShouldNotContain("secret words");

        var handled = await AsCallerAsync(Contact, null, s => s.MarkHandledAsync(problem.Id, Ct));
        (handled.Status, handled.Value!.ClosedAt is not null, handled.Value.CanMarkHandled).ShouldBe((200, true, false));
        await SweepProblemsAsync(after: "00:00:00");

        (await ProblemsAsync()).ShouldHaveSingleItem().HandledBy.ShouldBe(Contact); // not made again
        (await ItemsAsync()).Count.ShouldBe(2);
        // Nothing was restarted or cancelled.
        (await _replica.InstancesAsync(Tenants.A)).ShouldHaveSingleItem().SubStatus.ShouldBe(WorkflowSubStatus.Faulted);
    }

    [Fact]
    public async Task AFailedPostRunOfTheNewsroomIsAProblemToo()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.BadRequest, new { title = "never" });
        await NameAsync(Contact);
        var instance = await StuckRunAsync(WorkflowSubStatus.Faulted);
        // A post's run is bound to its post and has no record-run row: only its binding says whose it is.
        await DatabaseAsync(db => db.Set<RecordRunRow>().ExecuteDeleteAsync(Ct));
        await _replica.Engine.Services.GetRequiredService<IRunBindings>().InStoreAsync(Tenants.A, (store, ct) => store.AddAsync(new RunBindingRow
        {
            InstanceId = instance, RootInstanceId = instance, ProjectId = Guid.NewGuid(), PostId = 7, PressId = "daily",
            SectionId = Guid.NewGuid(), DefinitionId = Definition, CreatedAt = DateTimeOffset.UtcNow
        }, ct), Ct);

        await SweepProblemsAsync(after: "01:00:00");
        await SweepProblemsAsync(after: "01:00:00");

        var problem = (await RaisedAsync()).ShouldHaveSingleItem();
        (problem.Kind, problem.Record).ShouldBe(("failed", "content:post:7"));
        (await ItemsAsync()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AStuckStepCannotBeMarkedHandled()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.Conflict, new { title = "changed" });
        await NameAsync(Contact);
        await StuckRunAsync();
        await SweepProblemsAsync(after: "00:00:00");
        var problem = (await RaisedAsync()).ShouldHaveSingleItem();

        var answer = await AsCallerAsync(Contact, null, s => s.MarkHandledAsync(problem.Id, Ct));

        answer.Status.ShouldBe(400);
        (await RaisedAsync()).ShouldHaveSingleItem().ClosedAt.ShouldBeNull();
    }

    // Nobody may approve

    [Fact]
    public async Task AnApprovalNobodyMayGiveIsAProblemAtOnceAndClosesWhenSomeoneMay()
    {
        ModuleSays();
        _grants.InScope("company-wide", AccessScope.Tenant, Approvals);
        await StartEngineAsync();
        await NameAsync(Contact);
        await AskedAsync();

        await SweepProblemsAsync(after: "01:00:00");

        var problem = (await RaisedAsync()).ShouldHaveSingleItem();
        (problem.Kind, problem.Reason, problem.WorkflowName).ShouldBe(("nobody", "nobody-may-approve", Definition));
        (await ItemsAsync()).ShouldHaveSingleItem();

        _grants.InScope("nina", Desk, Approvals);
        await SweepProblemsAsync(after: "01:00:00");

        (await ProblemsAsync()).ShouldHaveSingleItem().ClosedAt.ShouldNotBeNull();
        (await ItemsAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task ApproversThatCannotBeLearnedAreAnAbnormalWait()
    {
        _providers.Approvers = _ => (HttpStatusCode.ServiceUnavailable, new { title = "down" });
        await StartEngineAsync();
        await PublishAsync(ApproversDecide());
        await StuckRunAsync();

        await UntilAsync(async () => (await ProblemsAsync()).Count == 1, "the watched wait");
        await SweepProblemsAsync(after: "00:00:00");
        (await RaisedAsync()).ShouldHaveSingleItem().Reason.ShouldBe("approvers-unknown");

        ModuleSays();
        _grants.InScope("nina", Desk, Approvals);
        await UntilAsync(async () => (await ProblemsAsync()).All(p => p.ClosedAt != null), "the wait to be over");
    }

    // A start that cannot happen

    [Fact]
    public async Task AStartThatCannotHappenIsAProblemUntilItsNoticeWorks()
    {
        await StartEngineAsync();
        await NameAsync(Contact);
        _providers.Submitted("o-1", Record, Definition);

        await Should.ThrowAsync<PlatformUnavailableException>(() => NoticeAsync("submitted", "o-1"));
        await Should.ThrowAsync<PlatformUnavailableException>(() => NoticeAsync("submitted", "o-1"));
        await SweepProblemsAsync(after: "01:00:00");
        (await RaisedAsync()).ShouldBeEmpty();

        await SweepProblemsAsync(after: "00:00:00");
        var problem = (await RaisedAsync()).ShouldHaveSingleItem();
        (problem.Kind, problem.Reason, problem.Record, problem.InstanceId).ShouldBe(("start", "start-no-workflow", Record, null));
        (await ItemsAsync()).ShouldHaveSingleItem();

        await PublishAsync(Chain(Remind()));
        await NoticeAsync("submitted", "o-1");
        await SweepUntilFinishedAsync();
        await SweepProblemsAsync(after: "00:00:00");

        (await ProblemsAsync()).ShouldHaveSingleItem().ClosedAt.ShouldNotBeNull();
        (await ItemsAsync()).Count.ShouldBe(2);
    }

    [Fact]
    public async Task AStartOfAModuleThatCannotBeUsedIsAProblemToo()
    {
        await StartEngineAsync(settings => settings.Remove("Workflows:Domains:hr:ClientSecret"));
        _providers.Submitted("o-1", Record, Definition);

        await Should.ThrowAsync<PlatformUnavailableException>(() => NoticeAsync("submitted", "o-1"));
        await SweepProblemsAsync(after: "00:00:00");

        (await RaisedAsync()).ShouldHaveSingleItem().Reason.ShouldBe("start-module");
    }

    // Who sees what

    [Fact]
    public async Task OnlyContactsAndWhoeverManagesTheTenantsWorkflowsSeeAnything()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.BadRequest, new { title = "never" });
        var run = await StuckRunAsync(WorkflowSubStatus.Faulted);
        await SweepProblemsAsync(after: "00:00:00");
        var problem = (await RaisedAsync()).ShouldHaveSingleItem();

        // Nobody is named: the problem is listed for the manager, who is told that nobody is alerted.
        var managed = (await AsCallerAsync("boss", AccessScope.Tenant, s => s.ListAsync(Ct))).Value!;
        (managed.ContactsNamed, managed.CanNameContacts, managed.Items.Single().RunId).ShouldBe((false, true, run));
        (await ItemsAsync()).ShouldBeEmpty();

        await NameAsync(Contact);

        var seen = (await AsCallerAsync(Contact, null, s => s.ListAsync(Ct))).Value!;
        (seen.ContactsNamed, seen.CanNameContacts, seen.Items.Single().RunId).ShouldBe((true, false, null));
        // A contact gets no say over who else hears.
        (await AsCallerAsync(Contact, null, s => s.ContactsAsync(Ct))).Status.ShouldBe(404);
        (await SetAsync(Contact, null, [Contact, "zed"])).Status.ShouldBe(404);

        // Someone else, and someone who manages workflows of one press only, find nothing.
        foreach (var (user, scope) in new[] { ("maya", (string?)null), ("press-chief", "press:1") })
        {
            (await AsCallerAsync(user, scope, s => s.ListAsync(Ct))).Status.ShouldBe(404);
            (await AsCallerAsync(user, scope, s => s.GetAsync(problem.Id, Ct))).Status.ShouldBe(404);
            (await AsCallerAsync(user, scope, s => s.MarkHandledAsync(problem.Id, Ct))).Status.ShouldBe(404);
            (await AsCallerAsync(user, scope, s => s.ContactsAsync(Ct))).Status.ShouldBe(404);
            (await SetAsync(user, scope, [user])).Status.ShouldBe(404);
        }
    }

    [Fact]
    public async Task ContactsAreMembersAndTheItemsFollowTheList()
    {
        await StartEngineAsync();
        await PublishAsync(Chain(Remind()));
        _providers.Command = (_, _) => (HttpStatusCode.BadRequest, new { title = "never" });
        await StuckRunAsync(WorkflowSubStatus.Faulted);
        await SweepProblemsAsync(after: "00:00:00");

        (await SetAsync("boss", AccessScope.Tenant, ["stranger"])).Status.ShouldBe(400);
        (await SetAsync("boss", AccessScope.Tenant,
            Enumerable.Range(0, 21).Select(i => $"member-{i}").ToArray())).Status.ShouldBe(400);

        (await SetAsync("boss", AccessScope.Tenant, [Contact, "paul"])).Status.ShouldBe(200);
        (await ItemsAsync()).Count.ShouldBe(2);

        (await SetAsync("boss", AccessScope.Tenant, ["paul"])).Status.ShouldBe(200);
        var removed = (await ItemsAsync())[2];
        removed.Type.ShouldBe("elsa.work-item-removed.v1");
        removed.Subject.ShouldEndWith($"~{Contact}");
        (await AsCallerAsync(Contact, null, s => s.ListAsync(Ct))).Status.ShouldBe(404);

        // Named again: the same item comes back, newer than its removal.
        (await SetAsync("boss", AccessScope.Tenant, ["paul", Contact])).Status.ShouldBe(200);
        var again = (await ItemsAsync())[3];
        (again.Type, again.Subject).ShouldBe(("elsa.work-item-assigned.v1", removed.Subject));
        again.Data.GetProperty("item").GetProperty("sequence").GetInt64().ShouldBe(3);
    }

    // Helpers

    private async Task<string> StuckRunAsync(WorkflowSubStatus status = WorkflowSubStatus.Suspended)
    {
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        return (await _replica.WaitForAsync(Tenants.A, status)).Id;
    }

    private async Task SweepProblemsAsync(string after)
    {
        _replica.Settings["Elsa:Problems:After"] = after;
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        var services = scope.ServiceProvider;
        await new ProblemSweep(services.GetRequiredService<WorkflowEventsDbContext>(),
                services.GetRequiredService<ProblemStore>(), _replica.Engine, _grants, TimeProvider.System,
                _replica.Settings, NullLogger<ProblemSweep>.Instance)
            .SweepAsync(Tenants.A, Ct);
    }

    private Task<List<WorkflowProblemRow>> ProblemsAsync() =>
        DatabaseAsync(db => db.Set<WorkflowProblemRow>().AsNoTracking().ToListAsync(Ct));

    private async Task<List<WorkflowProblemRow>> RaisedAsync() =>
        (await ProblemsAsync()).Where(p => p.RaisedAt is not null).ToList();

    /// <summary>What "My work" was told about problems, in order.</summary>
    private async Task<List<IntegrationEnvelope>> ItemsAsync() =>
        (await DatabaseAsync(db => db.Set<OutboxMessage>().AsNoTracking().ToListAsync(Ct)))
        .OrderBy(m => m.OccurredAt)
        .Select(m => JsonSerializer.Deserialize<IntegrationEnvelope>(m.Envelope, JsonSerializerOptions.Web)!)
        .Where(e => e.Subject!.StartsWith("elsa:workflow-problem:", StringComparison.Ordinal))
        .ToList();



    private async Task<T> AsCallerAsync<T>(string user, string? scope, Func<ProblemService, Task<T>> call)
    {
        await using var tenant = _replica.Host.CreateTenantScope(Tenants.A);
        return await call(new ProblemService(tenant.ServiceProvider.GetRequiredService<ProblemStore>(),
            new Caller(user, scope)));
    }

    /// <summary>Names contacts; every id but "stranger" is an active member.</summary>
    private Task<ProblemResult<ProblemContacts>> SetAsync(string user, string? scope, string[] ids) =>
        AsCallerAsync(user, scope, s => s.SetContactsAsync(new ProblemContacts(ids),
            (asked, _) => Task.FromResult<IReadOnlyCollection<string>>(asked.Where(id => id != "stranger").ToList()), Ct));

    private async Task NameAsync(params string[] ids) =>
        (await SetAsync("boss", AccessScope.Tenant, ids)).Status.ShouldBe(200);

    private static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 30)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Waited in vain for: {what}.");
            await Task.Delay(200, Ct);
        }
    }

    /// <summary>A person who holds <c>workflow.run</c> in one scope, or nowhere.</summary>
    private sealed record Caller(string User, string? Scope) : IAccessScopes
    {
        public string? UserId => User;
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes,
            CancellationToken ct = default) => Task.FromResult(false);
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Scope is not null && permission == "workflow.run" ? [Scope] : []);
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task<bool> UserHasPermissionAsync(string userId, string permission,
            IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) => Task.FromResult(false);
    }
}
