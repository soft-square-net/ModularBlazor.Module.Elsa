using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>What the pending decisions list says of a task: whom it waits for by kind only, and when it is overdue.</summary>
public class DecisionListRules_
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private static DecisionTaskRow Row(string? user = null, string? unit = null, string? permission = null,
        string? approvers = null, DateTimeOffset? due = null) => new()
    {
        Id = "t1", WorkflowInstanceId = "run1", WorkflowDefinitionId = "flow", AssigneeUserId = user,
        AssigneeUnitId = unit, AssigneePermission = permission, Approvers = approvers, DueAt = due, CreatedAt = Now,
        Question = """{"titles":{"en":"Approve?","ar":"اعتماد؟"},"choices":[]}"""
    };

    [Fact]
    public void A_task_waits_for_a_kind_never_a_name()
    {
        DecisionListRules.WaitsFor(Row(user: "olive")).ShouldBe("user");
        DecisionListRules.WaitsFor(Row(unit: "00000000-0000-0000-0000-000000000001")).ShouldBe("unit");
        DecisionListRules.WaitsFor(Row(permission: "content.publish")).ShouldBe("permission");
        DecisionListRules.WaitsFor(Row()).ShouldBe("nobody");
        System.Text.Json.JsonSerializer.Serialize(DecisionListRules.Of(Row(user: "olive"), Now)).ShouldNotContain("olive");
    }

    [Fact]
    public void A_task_is_overdue_only_after_its_due_time()
    {
        DecisionListRules.Of(Row(due: Now.AddMinutes(-1)), Now).Overdue.ShouldBeTrue();
        DecisionListRules.Of(Row(due: Now.AddMinutes(1)), Now).Overdue.ShouldBeFalse();
        DecisionListRules.Of(Row(), Now).Overdue.ShouldBeFalse();
        DecisionListRules.Of(Row(), Now).Titles["ar"].ShouldBe("اعتماد؟");
    }

    [Fact]
    public void Paging_is_bounded()
    {
        DecisionListRules.Paging(-3, 100000).ShouldBe((0, 100));
        DecisionListRules.Paging(null, null).ShouldBe((0, 25));
        DecisionListRules.Paging(50, 0).ShouldBe((50, 1));
    }
}
