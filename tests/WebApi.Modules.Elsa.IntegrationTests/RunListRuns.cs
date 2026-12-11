using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// The admin list of post runs against a real database: filtered by the post's state in NewsRoom, the run's status, and
/// the unit of a running shift, and only for the presses the caller's view right covers.
/// </summary>
[Collection(EngineTests.Collection)]
public class RunListRuns(PostgresServer server) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly PressAccess Admin = Access(view: "tenant");
    private readonly FakePlatform _platform = new();
    private readonly Guid _desk = Guid.NewGuid(); // the unit of shift 1
    private readonly Guid _other = Guid.NewGuid();
    private readonly Dictionary<string, string> _runs = []; // name -> instance id
    private Replica _replica = null!;

    private static PressAccess Access(string view) =>
        new(PressScope.From(view.Split(' ', StringSplitOptions.RemoveEmptyEntries)), PressScope.From([]), PressScope.From([]));

    public async ValueTask InitializeAsync()
    {
        _platform.ShiftUnit = _desk;
        _replica = await Replica.StartAsync(await server.NewDatabaseAsync(Ct), _platform, new RecordingMessenger());

        // Four posts: two in the desk's unit (one approved and waiting, one published and finished), one of another
        // unit, one of another press.
        await AddAsync("approved-desk", "a", _desk, ProjectStates.Approved, WorkflowSubStatus.Suspended, 1);
        await AddAsync("published-desk", "a", _desk, ProjectStates.Published, WorkflowSubStatus.Finished, 2);
        await AddAsync("approved-other", "a", _other, ProjectStates.Approved, WorkflowSubStatus.Suspended, 3);
        await AddAsync("approved-press-b", "b", _desk, ProjectStates.Approved, WorkflowSubStatus.Faulted, 4);
    }

    public async ValueTask DisposeAsync() => await _replica.DisposeAsync();

    private async Task AddAsync(string name, string press, Guid section, string state, WorkflowSubStatus sub, int postId)
    {
        var project = new FakeProject { Id = Guid.NewGuid(), SectionId = section, PostId = postId, State = state };
        _platform.Projects[project.Id] = project;
        var id = Guid.NewGuid().ToString("N");
        _runs[name] = id;
        await _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            await services.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
            {
                Id = id, DefinitionId = "post-flow", DefinitionVersionId = "post-flow:1", Version = 1,
                Status = sub is WorkflowSubStatus.Finished or WorkflowSubStatus.Faulted
                    ? WorkflowStatus.Finished : WorkflowStatus.Running,
                SubStatus = sub, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            }, ct);
            await services.GetRequiredService<IRunBindings>().InStoreAsync(Tenants.A, (store, token) => store.AddAsync(
                new RunBindingRow
                {
                    InstanceId = id, RootInstanceId = id, ProjectId = project.Id, PostId = postId, PressId = press,
                    SectionId = section, DefinitionId = "post-flow", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(postId)
                }, token), ct);
            return 0;
        });
    }

    private Task<RunListPage?> ListAsync(PressAccess access, string? state = null, string? status = null, int? shift = null) =>
        _replica.InTenantAsync(Tenants.A, (services, ct) =>
            RunLister.ListAsync(services, Tenants.A, access, RunListQuery.Of(state, status, shift, null, null), ct));

    private string[] Names(RunListPage? page) =>
        [.. page!.Items.Select(i => _runs.Single(r => r.Value == i.RunId).Key).Order()];

    [Fact]
    public async Task A_tenant_wide_viewer_sees_every_post_run_with_its_status_and_state()
    {
        var page = await ListAsync(Admin);
        Names(page).ShouldBe(["approved-desk", "approved-other", "approved-press-b", "published-desk"]);
        page!.Items.Single(i => i.PostId == 2).State.ShouldBe(ProjectStates.Published);
        page.Items.Single(i => i.PostId == 2).Status.ShouldBe("completed");
        page.Items.Single(i => i.PostId == 1).Status.ShouldBe("waiting");
        page.Items.Single(i => i.PostId == 4).Status.ShouldBe("faulted");
    }

    [Theory]
    [InlineData("Approved", new[] { "approved-desk", "approved-other", "approved-press-b" })]
    [InlineData("Published", new[] { "published-desk" })]
    [InlineData("Killed", new string[0])]
    public async Task The_post_state_filter_keeps_the_runs_of_posts_in_that_state(string state, string[] expected) =>
        Names(await ListAsync(Admin, state: state)).ShouldBe(expected);

    [Fact]
    public async Task The_status_filter_keeps_runs_in_that_status() =>
        Names(await ListAsync(Admin, status: "waiting")).ShouldBe(["approved-desk", "approved-other"]);

    [Fact]
    public async Task The_shift_filter_keeps_the_runs_of_the_posts_of_the_shifts_unit_and_combines_with_the_others()
    {
        // Shift 1 runs in the desk's unit.
        Names(await ListAsync(Admin, shift: 1)).ShouldBe(["approved-desk", "approved-press-b", "published-desk"]);
        Names(await ListAsync(Admin, state: "Approved", shift: 1)).ShouldBe(["approved-desk", "approved-press-b"]);
        Names(await ListAsync(Admin, state: "Approved", status: "waiting", shift: 1)).ShouldBe(["approved-desk"]);
        // A shift Shifts does not know has no posts.
        (await ListAsync(Admin, shift: 99))!.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_press_viewer_sees_only_the_runs_of_its_press_and_a_caller_without_the_right_sees_nothing()
    {
        Names(await ListAsync(Access("press:a"))).ShouldBe(["approved-desk", "approved-other", "published-desk"]);
        Names(await ListAsync(Access("press:b"))).ShouldBe(["approved-press-b"]);
        (await ListAsync(Access(""))).ShouldBeNull();
    }

    [Fact]
    public async Task A_state_NewsRoom_does_not_give_is_said_and_matches_no_state_filter()
    {
        _platform.Projects.Clear();
        var all = await ListAsync(Admin);
        all!.Items.ShouldAllBe(i => i.State == null);
        (await ListAsync(Admin, state: "Approved"))!.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task Paging_cuts_the_list_and_keeps_the_total()
    {
        var page = await _replica.InTenantAsync(Tenants.A, (services, ct) =>
            RunLister.ListAsync(services, Tenants.A, Admin, RunListQuery.Of(null, null, null, 1, 2), ct));
        page!.Total.ShouldBe(4);
        page.Items.Count.ShouldBe(2);
    }
}
