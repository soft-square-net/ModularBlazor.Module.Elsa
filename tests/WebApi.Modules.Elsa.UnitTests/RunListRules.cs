using Elsa.Workflows;
using Elsa.Workflows.Management.Entities;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>The admin lists of runs and workflows: what the filters keep and who sees what.</summary>
public class RunListRules
{
    private static PressScope Scope(bool tenant = false, params string[] presses) =>
        new(tenant, presses.ToHashSet(StringComparer.Ordinal));

    [Fact]
    public void Nobody_without_a_view_right_sees_anything()
    {
        Infrastructure.Runs.RunListRules.HasAnyRight(Scope()).ShouldBeFalse();
        Infrastructure.Runs.RunListRules.HasAnyRight(Scope(false, "p1")).ShouldBeTrue();
        Infrastructure.Runs.RunListRules.HasAnyRight(Scope(true)).ShouldBeTrue();
    }

    [Fact]
    public void A_press_view_right_reaches_only_runs_of_that_press()
    {
        var view = Scope(false, "p1");
        Infrastructure.Runs.RunListRules.MaySee(view, "p1").ShouldBeTrue();
        Infrastructure.Runs.RunListRules.MaySee(view, "p2").ShouldBeFalse();
        Infrastructure.Runs.RunListRules.MaySee(Scope(true), "p2").ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, null, "running", "Approved", true)]
    [InlineData("Approved", null, "running", "Approved", true)]
    [InlineData("approved", null, "waiting", "Approved", true)] // a state is matched without regard to case
    [InlineData("Published", null, "running", "Approved", false)]
    [InlineData("Published", null, "completed", null, false)] // NewsRoom did not answer: the state cannot match
    [InlineData(null, "waiting", "running", null, false)]
    [InlineData(null, "waiting", "waiting", null, true)] // a status filter needs no state
    [InlineData("InProduction", "waiting", "waiting", "InProduction", true)]
    [InlineData("InProduction", "faulted", "waiting", "InProduction", false)]
    public void A_run_matches_when_all_filters_agree(string? state, string? status, string runStatus, string? runState, bool expected) =>
        Infrastructure.Runs.RunListRules.Matches(new RunListQuery(state, status, null, 0, 25), runStatus, runState)
            .ShouldBe(expected);

    [Theory]
    [InlineData(WorkflowSubStatus.Finished, "completed")]
    [InlineData(WorkflowSubStatus.Cancelled, "cancelled")]
    [InlineData(WorkflowSubStatus.Faulted, "faulted")]
    [InlineData(WorkflowSubStatus.Suspended, "waiting")]
    [InlineData(WorkflowSubStatus.Executing, "running")]
    public void Elsas_sub_status_becomes_the_status_the_page_shows(WorkflowSubStatus sub, string expected) =>
        Infrastructure.Runs.RunListRules.StatusOf(sub).ShouldBe(expected);

    [Fact]
    public void The_query_is_cleaned_and_bounded()
    {
        var query = RunListQuery.Of("  Published ", " WAITING", 0, -5, 100000);
        (query.State, query.Status, query.ShiftId, query.Skip, query.Take).ShouldBe(("Published", "waiting", null, 0, 100));
        RunListQuery.Of(" ", "", 7, null, null).ShouldBe(new RunListQuery(null, null, 7, 0, 25));
    }

    [Theory]
    [InlineData("Published", "waiting", true)]
    [InlineData("published", null, true)]
    [InlineData("Nonsense", null, false)]
    [InlineData(null, "stuck", false)]
    public void Only_known_states_and_statuses_are_accepted(string? state, string? status, bool valid) =>
        RunListQuery.Of(state, status, null, null, null).IsValid.ShouldBe(valid);

    [Fact]
    public void Every_state_of_a_project_can_be_filtered_on()
    {
        string[] states = [ProjectStates.Approved, ProjectStates.NeedsModeration, ProjectStates.InProduction,
            ProjectStates.ReadyForDesk, ProjectStates.Scheduled, ProjectStates.Published, ProjectStates.Killed];
        RunListQuery.KnownStates.ShouldBe(states);
    }

    // The workflow list

    private static WorkflowDefinition Definition(string id, string? label)
    {
        var definition = new WorkflowDefinition { DefinitionId = id, Name = id, Version = 3, IsPublished = true };
        if (label is not null) definition.CustomProperties[PressLabel.Property] = label;
        return definition;
    }

    private static PressAccess Grants(PressScope view, PressScope? design = null) =>
        new(view, design ?? Scope(), Scope());

    [Fact]
    public void A_press_sees_its_own_workflows_and_the_shipped_defaults_but_not_the_tenants_other_ones()
    {
        var access = Grants(Scope(false, "p1"));
        DefinitionListRules.MaySee(access, Definition("a", "p1"), shipped: false).ShouldBeTrue();
        DefinitionListRules.MaySee(access, Definition("b", "p2"), shipped: false).ShouldBeFalse();
        DefinitionListRules.MaySee(access, Definition("c", null), shipped: true).ShouldBeTrue();
        DefinitionListRules.MaySee(access, Definition("d", null), shipped: false).ShouldBeFalse();
    }

    [Fact]
    public void A_viewer_may_change_a_workflow_only_with_a_design_right_for_it()
    {
        var access = Grants(Scope(true), Scope(false, "p1"));
        DefinitionListRules.Of(Definition("a", "p1"), access, false).CanDesign.ShouldBeTrue();
        DefinitionListRules.Of(Definition("b", "p2"), access, false).CanDesign.ShouldBeFalse();
        DefinitionListRules.Of(Definition("c", null), access, true).CanDesign.ShouldBeFalse(); // a default is the tenant's
        DefinitionListRules.Of(Definition("c", null), Grants(Scope(true), Scope(true)), true).CanDesign.ShouldBeTrue();
        var item = DefinitionListRules.Of(Definition("a", "p1"), access, false);
        (item.DefinitionId, item.Press, item.Version, item.Published).ShouldBe(("a", "p1", 3, true));
    }
}
