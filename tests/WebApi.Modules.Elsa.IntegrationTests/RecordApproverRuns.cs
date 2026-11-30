using System.Net;
using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Contracts.WorkItems;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Data.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>Ask user for the approvers of a provider's record: who is asked, who may answer, and what is refused.</summary>
public sealed partial class ProviderRuns
{
    private const string Desk = "unit:desk";
    private const string Company = "unit:company";
    private const string Approvals = FakeProviders.DecisionPermission;

    /// <summary>What the module says: the desk, then the company, never the requester, unless a test changes it.</summary>
    private void ModuleSays(string[]? levels = null, string? refuses = null) =>
        _providers.Approvers = request => (HttpStatusCode.OK,
            new WorkflowApproversResponse((levels ?? [Desk, Company]).Select(s => (IReadOnlyList<string>)[s]).ToList())
            {
                Excluded = ["sara"], Refused = refuses is not null && request.UserId == refuses
            });

    private static AskUser AskApprovers(string key = "approve")
    {
        var ask = Ask();
        ask.UserId = null!;
        ask.ApproversOf = new Input<string?>(key);
        return ask;
    }

    private static Flowchart ApproversDecide()
    {
        var ask = AskApprovers();
        return Chain(ask, Approve("approve-step"), outcome: "approve");
    }

    private async Task<DecisionTaskRow> AskedAsync()
    {
        await PublishAsync(ApproversDecide());
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");
        await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        return await TaskAsync();
    }

    private Task<DecisionTaskRow> TaskAsync() =>
        DatabaseAsync(db => db.Set<DecisionTaskRow>().AsNoTracking().SingleAsync(Ct));

    private async Task<DecisionResult> AsAsync(string user, Func<DecisionService, Task<DecisionResult>> call)
    {
        await using var scope = _replica.Host.CreateTenantScope(Tenants.A);
        return await call(new DecisionService(scope.ServiceProvider.GetRequiredService<DecisionStore>(), _grants,
            _replica.Engine, TimeProvider.System, NullLogger<DecisionService>.Instance));
    }

    private Task<DecisionResult> OpenAsync(string user, string task, string? actor = null) =>
        AsAsync(user, service => service.GetAsync(Tenants.A, user, task, Ct, actor));

    private Task<DecisionResult> DecideAsync(string user, string task, string choice = "approve", string? actor = null) =>
        AsAsync(user, service => service.AnswerAsync(Tenants.A, user, task, new DecisionAnswerRequest(choice), Ct, actor));

    /// <summary>The newest work item "My work" was told about.</summary>
    private async Task<WorkItemSnapshot> PublishedItemAsync() =>
        (await DatabaseAsync(db => db.Set<OutboxMessage>().AsNoTracking().ToListAsync(Ct)))
        .Select(m => JsonSerializer.Deserialize<soft.square.net.WebApi.Contracts.Messaging.IntegrationEnvelope>(
            m.Envelope, JsonSerializerOptions.Web)!)
        .Where(e => e.Data.TryGetProperty("item", out _))
        .Select(e => e.Data.GetProperty("item").Deserialize<WorkItemSnapshot>(JsonSerializerOptions.Web)!)
        .MaxBy(i => i.Sequence)!;

    [Fact]
    public async Task AnApprovalIsForWhoeverMayApproveTheRecordAndNobodyElse()
    {
        ModuleSays();
        _grants.InScope("nina", Desk, Approvals);
        _grants.InScope("head", Company, Approvals);
        _grants.InScope("sara", Desk, Approvals);
        _grants.InScope("sibling", "unit:sports", Approvals);
        _grants.InScope("child", "unit:desk-night", Approvals);
        _grants.InScope("company-wide", AccessScope.Tenant, Approvals);
        _grants.InScope("submitter", Desk, "leave.request.submit");
        await StartEngineAsync();

        var task = await AskedAsync();

        var asked = _providers.ApproverCalls.ShouldHaveSingleItem();
        (asked.Client, asked.Tenant, asked.Path).ShouldBe(
            (FakeProviders.DomainClient, Tenants.A, "/api/leave/workflow/requests/42/approvers"));
        asked.Json.GetProperty("runId").GetString().ShouldBe(task.WorkflowInstanceId);
        asked.Json.GetProperty("record").GetString().ShouldBe(Record);
        asked.Json.GetProperty("area").GetString().ShouldBe("unit:people");
        (asked.Json.TryGetProperty("userId", out var nobody) && nobody.ValueKind != JsonValueKind.Null).ShouldBeFalse();
        (task.AssigneeUserId, task.AssigneeUnitId, task.AssigneePermission, task.ApproversAction, task.ApproversActionVersion)
            .ShouldBe((null, null, Approvals, "approve", 1));
        var item = await PublishedItemAsync();
        item.Assignee.ShouldBe(WorkItemAssignee.Approvers(Approvals));
        item.Approvers!.AllScopes().ShouldBe([Desk, Company]);
        item.Approvers.Excluded.ShouldBe(["sara"]);
        (await JournalAsync(task.WorkflowInstanceId)).ShouldContain(m =>
            m.Contains("1 approver(s) are told first, from level 1 of 2") && !m.Contains("nina"));

        var calls = _providers.ApproverCalls.Count;
        // Without the permission below the whole tenant the module is not even asked.
        foreach (var stranger in (string[])["nobody", "company-wide", "submitter"])
        {
            (await OpenAsync(stranger, task.Id)).Status.ShouldBe(404, stranger);
            (await DecideAsync(stranger, task.Id)).Status.ShouldBe(404, stranger);
        }
        _providers.ApproverCalls.Count.ShouldBe(calls);
        foreach (var other in (string[])["sara", "sibling", "child"])
        {
            (await OpenAsync(other, task.Id)).Status.ShouldBe(404, other);
            (await DecideAsync(other, task.Id)).Status.ShouldBe(404, other);
        }
        // The requester acting as an approver is still the requester.
        (await OpenAsync("nina", task.Id, actor: "sara")).Status.ShouldBe(404);
        (await DecideAsync("nina", task.Id, actor: "sara")).Status.ShouldBe(404);
        (await TaskAsync()).State.ShouldBe(DecisionTaskState.Open);
        (await OpenAsync("nina", task.Id)).Task!.CanAnswer.ShouldBeTrue();

        // Someone higher up may decide straight away.
        (await DecideAsync("head", task.Id)).Status.ShouldBe(200);

        var question = _providers.ApproverCalls[^1].Json;
        (question.GetProperty("userId").GetString(), question.GetProperty("choice").GetString())
            .ShouldBe(("head", "approve"));
        await SweepUntilFinishedAsync();
        _providers.Commands.ShouldHaveSingleItem().Json.GetProperty("decision").GetProperty("userId").GetString()
            .ShouldBe("head");
        (await DecideAsync("nina", task.Id)).Status.ShouldBe(409);
    }

    [Fact]
    public async Task AChoiceTheModuleRefusesStoresNothingAndTheQuestionStaysOpen()
    {
        ModuleSays(refuses: "nina");
        _grants.InScope("nina", Desk, Approvals);
        _grants.InScope("head", Company, Approvals);
        await StartEngineAsync();
        var task = await AskedAsync();

        var refused = await DecideAsync("nina", task.Id);

        refused.Status.ShouldBe(400);
        var error = refused.Problem!.Errors!.ShouldHaveSingleItem();
        (error.Field, error.Code).ShouldBe((DecisionFieldError.ChoiceField, DecisionService.NotAllowed));
        var still = await TaskAsync();
        (still.State, still.AnsweredBy).ShouldBe((DecisionTaskState.Open, null));
        _providers.Commands.ShouldBeEmpty();
        (await DecideAsync("head", task.Id)).Status.ShouldBe(200);
    }

    [Fact]
    public async Task WhileTheModuleCannotBeAskedNoQuestionIsMadeAndNoAnswerIsStored()
    {
        _providers.Approvers = _ => (HttpStatusCode.ServiceUnavailable, new { title = "later" });
        _grants.InScope("nina", Desk, Approvals);
        await StartEngineAsync();
        // A computed title has to be there still when the step comes back from waiting for the module.
        var title = new Variable<string>("title", "Approve this leave?") { Id = "title" };
        var flow = ApproversDecide();
        flow.Variables.Add(title);
        flow.Activities.OfType<AskUser>().Single().Title = new Input<string?>(title);
        await PublishAsync(flow);
        _providers.Submitted("o-1", Record, Definition);
        await NoticeAsync("submitted", "o-1");

        var run = await _replica.WaitForAsync(Tenants.A, WorkflowSubStatus.Suspended);
        (await DatabaseAsync(db => db.Set<DecisionTaskRow>().CountAsync(Ct))).ShouldBe(0);
        (await JournalAsync(run.Id)).ShouldContain(m => m.Contains("answered 503 about who approves"));

        ModuleSays();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (await DatabaseAsync(db => db.Set<DecisionTaskRow>().CountAsync(Ct)) == 0)
        {
            DateTime.UtcNow.ShouldBeLessThan(until);
            await Task.Delay(500, Ct);
            await _replica.SweepAsync(Tenants.A);
        }

        var task = await TaskAsync();
        task.ReadQuestion().Titles["en"].ShouldBe("Approve this leave?");
        _providers.Approvers = _ => (HttpStatusCode.ServiceUnavailable, new { title = "later" });
        (await DecideAsync("nina", task.Id)).Status.ShouldBe(503);
        (await TaskAsync()).AnsweredBy.ShouldBeNull();
        // Opening goes by what the module said last.
        (await OpenAsync("nina", task.Id)).Status.ShouldBe(200);

        ModuleSays();
        (await DecideAsync("nina", task.Id)).Status.ShouldBe(200);
        await SweepUntilFinishedAsync();
        _providers.Commands.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARecordThatMovedAndARemovedPermissionChangeWhoMayAnswerAtOnce()
    {
        ModuleSays();
        _grants.InScope("nina", Desk, Approvals);
        _grants.InScope("mo", "unit:moved", Approvals);
        _grants.InScope("gone", "unit:moved", Approvals);
        await StartEngineAsync();
        var task = await AskedAsync();
        var first = await PublishedItemAsync();

        ModuleSays(levels: ["unit:moved"]);

        (await DecideAsync("nina", task.Id)).Status.ShouldBe(404);
        (await TaskAsync()).Version.ShouldBeGreaterThan(task.Version);
        var item = await PublishedItemAsync();
        item.Sequence!.Value.ShouldBeGreaterThan(first.Sequence!.Value);
        item.Approvers!.AllScopes().ShouldBe(["unit:moved"]);
        (await OpenAsync("mo", task.Id)).Status.ShouldBe(200);
        _grants.Remove("gone");
        (await DecideAsync("gone", task.Id)).Status.ShouldBe(404);
        (await DecideAsync("mo", task.Id)).Status.ShouldBe(200);
    }

    [Fact]
    public async Task AModuleThatNowNamesAnotherPermissionDecidesNothing()
    {
        ModuleSays();
        _grants.InScope("nina", Desk, Approvals);
        _grants.InScope("nina", Desk, "leave.request.submit");
        await StartEngineAsync();
        var task = await AskedAsync();

        _providers.ApprovePermission = "leave.request.submit";
        await Task.Delay(20, Ct);

        (await DecideAsync("nina", task.Id)).Status.ShouldBe(503);
        var still = await TaskAsync();
        (still.State, still.AssigneePermission, still.Approvers).ShouldBe((DecisionTaskState.Open, Approvals, task.Approvers));
    }

    [Fact]
    public async Task OfTwoApproversAnsweringAtOnceOneWins()
    {
        ModuleSays();
        _grants.InScope("nina", Desk, Approvals);
        _grants.InScope("head", Company, Approvals);
        await StartEngineAsync();
        var task = await AskedAsync();

        var both = await Task.WhenAll(DecideAsync("nina", task.Id), DecideAsync("head", task.Id));

        both.Select(r => r.Status).Order().ShouldBe([200, 409]);
        await SweepUntilFinishedAsync();
        _providers.Commands.Count.ShouldBe(1);
    }

    [Fact]
    public async Task WhenNobodyMayApproveTheRunSaysSoAndTheQuestionWaits()
    {
        ModuleSays();
        _grants.InScope("company-wide", AccessScope.Tenant, Approvals);
        await StartEngineAsync();

        var task = await AskedAsync();

        (await JournalAsync(task.WorkflowInstanceId)).ShouldContain(m => m.Contains("No one can approve this yet"));
        _grants.InScope("nina", Desk, Approvals);
        (await DecideAsync("nina", task.Id)).Status.ShouldBe(200);
    }

    [Theory]
    [InlineData("user", "only one")]
    [InlineData("no-route", "says who approves")]
    [InlineData("no-decision", "says who approves")]
    [InlineData("unknown", "says who approves")]
    [InlineData("computed", "must be written")]
    [InlineData("other-permission", "another decision permission")]
    [InlineData("alone", "works only in a workflow with steps")]
    public async Task AQuestionForApproversThatCouldNotBeAskedIsRefusedAtPublish(string wrong, string why)
    {
        if (wrong != "no-route") ModuleSays();
        await StartEngineAsync();
        var ask = AskApprovers(wrong switch { "no-decision" => "remind", "unknown" => "nothing", _ => "approve" });
        if (wrong == "user") ask.UserId = new Input<string?>("maya");
        if (wrong == "computed")
            ask.ApproversOf = new Input<string?>(new global::Elsa.Expressions.Models.Expression("Input", "approver"));
        var step = Approve("approve-step");
        if (wrong == "other-permission") step.Type = Infrastructure.Providers.ProviderTypes.Action("leave", "escalate");

        var errors = await PublishErrorsAsync(wrong == "alone" ? Chain(ask) : Chain(ask, step, outcome: "approve"));

        errors.ShouldContain(e => e.Contains(why), string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void TheModuleTellsAPlatformThatKnowsApproversFromOneThatDoesNot()
    {
        ApproverSupport.IsIn(typeof(DecisionAssignee).Assembly).ShouldBeTrue();
        ApproverSupport.IsIn(typeof(object).Assembly).ShouldBeFalse();
    }
}
