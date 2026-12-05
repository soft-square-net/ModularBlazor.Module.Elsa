using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>The "Grant permission" activity in real runs: whom it grants, where, until when, and who may publish it.</summary>
[Collection(EngineTests.Collection)]
public sealed class GrantRuns(PostgresServer server) : IAsyncLifetime
{
    private const string Full = "content.richtext.full";
    private const string Named = "nadia";
    private const int PostId = 42;

    private static readonly Guid Section = Guid.Parse("7f1d2c3b-1111-2222-3333-444455556666");
    private static readonly DateTimeOffset ShiftEnd = DateTimeOffset.UtcNow.AddHours(3);

    private readonly FakePlatform _platform = new() { PostBinding = "grant-flow", ShiftUnit = Section, FirstShiftEndsAt = ShiftEnd };
    private readonly FakeGrants _grants = new();
    private readonly Caller _caller = new();
    private readonly Guid _content = Guid.NewGuid();
    private string _database = "";
    private Replica _replica = null!;
    private FakeProject _project = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Main => NewsroomWorkflows.InstanceId(Tenants.A, _project.Id);

    public async ValueTask InitializeAsync()
    {
        _project = new FakeProject { Id = Guid.NewGuid(), SectionId = Section, PostId = PostId };
        _platform.Projects[_project.Id] = _project;
        _platform.UnitCategories[Section] = ["news"];
        var post = new FakePost { Id = PostId, OwnerId = "author" };
        post.Attached.Add((_content, true));
        _platform.Posts[PostId] = post;
        _platform.Contents[_content] = new FakeContent { Id = _content };
        _platform.Rota.Add(new RotaMember("wren", "writer", false, DateTimeOffset.UtcNow, null));
        _database = await server.NewDatabaseAsync(Ct);
        _replica = await Replica.StartAsync(_database, _platform, new RecordingMessenger(),
            new Dictionary<string, string?>
            {
                ["Elsa:Newsroom:ManagerDelay"] = "00:00:00",
                ["Elsa:Newsroom:RetryDelay"] = "00:00:01"
            },
            configureHost: host =>
            {
                host.AddSingleton<IGrantStore>(_grants);
                host.AddSingleton<IPermissionCatalog>(new Catalog());
                host.AddSingleton<IHttpContextAccessor>(_caller);
            });
        await _replica.Engine.ImportShippedAsync(Tenants.A, Ct);
    }

    public async ValueTask DisposeAsync() => await _replica.DisposeAsync();

    [Fact]
    public async Task A_named_user_gets_the_post_and_its_contents_while_on_shift_and_nothing_else()
    {
        _platform.Rota.Add(new RotaMember(Named, "writer", false, DateTimeOffset.UtcNow, null));

        await StartPostRunAsync(new RunGrantPermission { Permission = new(Full), UserId = new(Named) });

        await UntilAsync(() => Held(Main).Count == 2, "the grants");
        var held = Held(Main);
        held.ShouldAllBe(g => g.UserId == Named && g.Permission == Full);
        held.Select(g => g.Scope).Order().ShouldBe(new[] { $"content:{_content:D}", $"post:{PostId}" }.Order());
        held.ShouldAllBe(g => g.ValidFrom == null);
        held[0].ValidTo!.Value.ShouldBe(ShiftEnd, TimeSpan.FromSeconds(1));

        // Looking again changes nothing.
        var writes = _grants.Replacements;
        await SweepAsync();
        _grants.Replacements.ShouldBe(writes);
    }

    [Fact]
    public async Task Without_a_shift_it_waits_for_the_check_in_and_after_that_shift_nothing_more_is_granted()
    {
        await StartPostRunAsync(new RunGrantPermission { Permission = new(Full), UserId = new(Named) });
        await SweepAsync();
        Held(Main).ShouldBeEmpty();

        _platform.Change(() => _platform.Rota.Add(new RotaMember(Named, "writer", false, DateTimeOffset.UtcNow, null)));
        await ShiftEventAsync("shifts.checked-in.v1");
        Held(Main).Count.ShouldBe(2);

        // An early check-out ends it.
        _platform.Change(() =>
        {
            _platform.Rota.RemoveAll(m => m.UserId == Named);
            _platform.Rota.Add(new RotaMember(Named, "writer", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        });
        await ShiftEventAsync("shifts.checked-out.v1");
        Held(Main).ShouldBeEmpty();

        // Their next shift does not bring it back.
        _platform.Change(() =>
        {
            _platform.FirstShiftEnded = true;
            _platform.Shifts.Add(new FakeShift
            {
                Id = 2, UnitId = Section, Rota = [new(Named, "writer", false, DateTimeOffset.UtcNow, null)]
            });
        });
        await ShiftEventAsync("shifts.checked-in.v1");
        await SweepAsync();
        Held(Main).ShouldBeEmpty();
    }

    [Fact]
    public async Task In_a_contents_run_it_follows_the_assignee_and_reaches_that_content_only()
    {
        _platform.Rota.Add(new RotaMember("sami", "reviewer", false, DateTimeOffset.UtcNow, null));
        await PublishAsync("grant-content",
            new Sequence { Activities = { new RunGrantPermission { Permission = new(Full) }, new RunContentTask() } });
        await StartPostRunAsync(null, new RunProduceContents { ContentWorkflowId = new("grant-content") });
        await Replica.UntilAsync(() => _platform.Contents[_content].AssigneeId == "wren", "the content's task");

        await ContentEventAsync();
        var instance = (await _replica.InstancesAsync(Tenants.A)).Single(i => i.Id != Main).Id;
        var held = Held(instance).ShouldHaveSingleItem();
        (held.UserId, held.Permission, held.Scope).ShouldBe(("wren", Full, $"content:{_content:D}"));
        Held(Main).ShouldBeEmpty();

        _platform.Change(() => _platform.Contents[_content].AssigneeId = "sami");
        await ContentEventAsync();
        Held(instance).ShouldHaveSingleItem().UserId.ShouldBe("sami");

        // Handed in: the content's run ends, and holds nothing.
        _platform.Change(() =>
        {
            _platform.Contents[_content].AcceptedRevision = 1;
            _platform.Contents[_content].Stage = "accepted";
        });
        await ContentEventAsync();
        await UntilAsync(() => Held(instance).Count == 0, "the content run's end");
    }

    [Fact]
    public async Task A_killed_project_takes_its_grants_back()
    {
        _platform.Rota.Add(new RotaMember(Named, "writer", false, DateTimeOffset.UtcNow, null));
        await StartPostRunAsync(new RunGrantPermission { Permission = new(Full), UserId = new(Named) });
        await UntilAsync(() => Held(Main).Count > 0, "the grants");

        _project.State = ProjectStates.Killed;
        await _replica.DeliverAsync(Tenants.A, "newsroom.project-state-changed.v1", $"project:{_project.Id:D}",
            new { projectId = _project.Id, state = ProjectStates.Killed });

        await UntilAsync(() => Held(Main).Count == 0, "the revocation");
    }

    [Fact]
    public async Task A_failed_run_holds_nothing()
    {
        _platform.Rota.Add(new RotaMember(Named, "writer", false, DateTimeOffset.UtcNow, null));

        await StartPostRunAsync(new RunGrantPermission { Permission = new(Full), UserId = new(Named) },
            new global::Elsa.Workflows.Activities.Fault());

        await UntilAsync(() => _grants.Replacements >= 2, "the grant and its revocation");
        Held(Main).ShouldBeEmpty();
        await SweepAsync();
        Held(Main).ShouldBeEmpty();
    }

    [Fact]
    public async Task Publishing_a_workflow_that_grants_takes_the_right_to_manage_grants()
    {
        _caller.MayGrant = false;

        await Should.ThrowAsync<Exception>(() => PublishAsync("not-allowed",
            new RunGrantPermission { Permission = new(Full) }));

        (await VersionsAsync("not-allowed")).ShouldBe(0);
        _caller.MayGrant = true;
        await PublishAsync("allowed", new RunGrantPermission { Permission = new(Full) });
        (await VersionsAsync("allowed")).ShouldBe(1);
    }

    [Theory]
    [InlineData("content.publish")]
    [InlineData("access.grants.manage")]
    [InlineData("")]
    public async Task A_permission_workflows_may_not_grant_cannot_be_published(string permission)
    {
        var errors = await _replica.InTenantAsync<IReadOnlyList<string>>(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = "refused";
            definition.Name = "refused";
            definition.MaterializerName = global::Elsa.Workflows.Management.Materializers.JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = services.GetRequiredService<IActivitySerializer>()
                .Serialize(new RunGrantPermission { Permission = new(permission) });
            var result = await publisher.PublishAsync(definition, ct);
            result.Succeeded.ShouldBeFalse();
            return result.ValidationErrors.Select(e => e.Message).ToList();
        });

        errors.ShouldContain(e => e.StartsWith("Grant permission", StringComparison.Ordinal));
    }

    private async Task StartPostRunAsync(IActivity? grant, params IActivity[] then)
    {
        var steps = new Sequence();
        if (grant is not null) steps.Activities.Add(grant);
        foreach (var step in then) steps.Activities.Add(step);
        // Something that waits, so that the run goes on.
        if (then.Length == 0) steps.Activities.Add(new RunProduceContents());
        await PublishAsync("grant-flow", steps);
        await _replica.ApproveAsync(Tenants.A, _project);
    }

    private Task PublishAsync(string definitionId, IActivity root) => _replica.PublishAsync(Tenants.A, root, definitionId);

    private Task<int> VersionsAsync(string definitionId) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
            (await services.GetRequiredService<global::Elsa.Workflows.Management.IWorkflowDefinitionStore>().FindManyAsync(
                new global::Elsa.Workflows.Management.Filters.WorkflowDefinitionFilter { DefinitionId = definitionId }, ct))
            .Count());

    private List<AccessGrant> Held(string instanceId) =>
        [.. _grants.ListAsync(null, RunGrants.Source(instanceId), Ct).Result];

    private Task SweepAsync() => _replica.InTenantAsync(Tenants.A, async (services, ct) =>
    {
        await services.GetRequiredService<RunGrants>().SweepAsync(ct);
        return true;
    });

    private Task ShiftEventAsync(string type) =>
        _replica.DeliverAsync(Tenants.A, type, "shift:1", new { unitId = Section });

    private Task ContentEventAsync() =>
        _replica.DeliverAsync(Tenants.A, "content.work-item-changed.v1", $"content:content:{_content:D}", new { });

    private static Task UntilAsync(Func<bool> condition, string what) => Replica.UntilAsync(condition, what);

    /// <summary>The request that publishes: with or without the right to write workflows that grant.</summary>
    private sealed class Caller : IHttpContextAccessor
    {
        public bool MayGrant { get; set; } = true;

        public HttpContext? HttpContext
        {
            get
            {
                var context = new DefaultHttpContext();
                context.Items[GrantGuard.Item] = MayGrant;
                return context;
            }
            set { }
        }
    }

    private sealed class Catalog : IPermissionCatalog
    {
        public Task<IReadOnlyList<ModulePermissionSet>> ListAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ModulePermissionSet>>(
                [new("content", "Content", [new("content.richtext.basic"), new("content.richtext.full")])]);
    }
}
