using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

public class ElsaWorkflowPermissions
{
    [Theory]
    [InlineData("GET", "/elsa/api/workflow-definitions", "workflow.view")]
    [InlineData("HEAD", "/elsa/api/activity-descriptors", "workflow.view")]
    [InlineData("POST", "/elsa/api/workflow-definitions", "workflow.design")]
    [InlineData("DELETE", "/elsa/api/workflow-definitions/abc", "workflow.design")]
    [InlineData("POST", "/elsa/api/bulk-actions/publish/workflow-definitions", "workflow.design")]
    [InlineData("POST", "/elsa/api/workflow-definitions/abc/execute", "workflow.run")]
    [InlineData("GET", "/elsa/api/workflow-definitions/abc/execute", "workflow.run")]
    [InlineData("POST", "/elsa/api/workflow-definitions/abc/dispatch", "workflow.run")]
    [InlineData("POST", "/elsa/api/workflow-definitions/abc/bulk-dispatch", "workflow.run")]
    [InlineData("POST", "/ELSA/API/Workflow-Definitions/abc/Execute", "workflow.run")]
    [InlineData("GET", "/elsa/api/workflow-instances", "workflow.run")]
    [InlineData("DELETE", "/elsa/api/workflow-instances/abc", "workflow.run")]
    [InlineData("POST", "/elsa/api/events/approved/trigger", "workflow.run")]
    [InlineData("GET", "/elsa/api/bookmarks/resume", "workflow.run")]
    [InlineData("GET", "/elsa/api/resume/abc", "workflow.run")]
    [InlineData("POST", "/elsa/api/tasks/abc/complete", "workflow.run")]
    [InlineData("GET", "/workflows/anything", "workflow.run")]
    [InlineData("POST", "/newsroom/dry-run", "workflow.design")]
    public void A_request_needs_the_permission_of_what_it_does(string method, string path, string permission) =>
        ElsaWorkflowPermissionMiddleware.RequiredPermission(method, new PathString(path)).ShouldBe(permission);

    /// <summary>What the caller holds: the scopes of each permission.</summary>
    private sealed class Grants(Dictionary<string, string[]> held) : IAccessScopes
    {
        public string? UserId => "user";
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(held.GetValueOrDefault(permission) ?? []);
        // As the host answers it: true for a grant in any scope.
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult(held.ContainsKey(permission));
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> UserHasPermissionAsync(string userId, string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static async Task<(int Status, bool Reached)> CallAsync(Grants grants, string method, string path)
    {
        var reached = false;
        var middleware = new ElsaWorkflowPermissionMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        }, new ConfigurationBuilder().Build());
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user")], "test"));
        context.Request.Method = method;
        context.Request.Path = path;

        await middleware.InvokeAsync(context, grants);

        return (context.Response.StatusCode, reached);
    }

    [Theory]
    [InlineData("press:1")]
    [InlineData("category:sports")]
    public async Task A_grant_for_one_scope_opens_nothing_of_the_api(string scope)
    {
        var grants = new Grants(new() { ["workflow.view"] = [scope], ["workflow.design"] = [scope], ["workflow.run"] = [scope] });

        foreach (var (method, path) in new[]
        {
            ("GET", "/elsa/api/workflow-definitions"), ("POST", "/elsa/api/workflow-definitions"),
            ("GET", "/elsa/api/workflow-instances"), ("POST", "/elsa/api/events/approved/trigger"),
            ("GET", "/workflows/anything"), ("POST", "/newsroom/dry-run")
        })
        {
            var (status, reached) = await CallAsync(grants, method, path);
            status.ShouldBe(StatusCodes.Status403Forbidden, $"{method} {path}");
            reached.ShouldBeFalse($"{method} {path}");
        }
    }

    [Fact]
    public async Task A_tenant_wide_grant_opens_what_its_permission_is_for_and_no_more()
    {
        var viewer = new Grants(new() { ["workflow.view"] = [AccessScope.Tenant], ["workflow.design"] = ["press:1"] });

        (await CallAsync(viewer, "GET", "/elsa/api/workflow-definitions")).Reached.ShouldBeTrue();
        (await CallAsync(viewer, "POST", "/elsa/api/workflow-definitions")).Reached.ShouldBeFalse();
        (await CallAsync(viewer, "GET", "/elsa/api/workflow-instances")).Reached.ShouldBeFalse();
    }

    [Fact]
    public async Task An_anonymous_caller_never_reaches_the_engine()
    {
        var reached = false;
        var middleware = new ElsaWorkflowPermissionMiddleware(_ =>
        {
            reached = true;
            return Task.CompletedTask;
        }, new ConfigurationBuilder().Build());
        var context = new DefaultHttpContext();

        await middleware.InvokeAsync(context, null!); // no grant is even looked up

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        reached.ShouldBeFalse();
    }

    [Theory]
    [InlineData("GET", "/elsa/api/workflow-instances", true)]
    [InlineData("GET", "/elsa/api/workflow-instances/abc", true)]
    [InlineData("GET", "/elsa/api/workflow-instances/abc/journal", true)]
    [InlineData("POST", "/elsa/api/workflow-instances", true)]
    [InlineData("POST", "/elsa/api/workflow-instances/abc/journal", true)]
    [InlineData("POST", "/elsa/api/activity-executions/report", true)]
    [InlineData("GET", "/elsa/api/activity-execution-summaries/list", true)]
    [InlineData("GET", "/elsa/api/workflow-instances/abc/export", false)]
    [InlineData("POST", "/elsa/api/workflow-instances/abc/export", false)]
    [InlineData("POST", "/elsa/api/workflow-instances/abc/variables", false)]
    [InlineData("DELETE", "/elsa/api/workflow-instances/abc", false)]
    [InlineData("POST", "/elsa/api/workflow-definitions/abc/export", false)]
    [InlineData("GET", "/elsa/api/workflow-definitions", false)]
    public void Only_calls_that_read_runs_count_as_reading_runs(string method, string path, bool reads) =>
        ElsaWorkflowPermissionMiddleware.ReadsRuns(method, new PathString(path)).ShouldBe(reads);

    private static async Task<(int Status, PressAccess? Access)> FilteredAsync(Grants grants, string method, string path)
    {
        PressAccess? access = null;
        var middleware = new ElsaWorkflowPermissionMiddleware(
            http =>
            {
                access = (PressAccess)http.Items[PressAccess.Item]!;
                return Task.CompletedTask;
            },
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Elsa:PressFilter"] = "true" }).Build());
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user")], "test"));
        context.Request.Method = method;
        context.Request.Path = path;
        await middleware.InvokeAsync(context, grants);
        return (context.Response.StatusCode, access);
    }

    [Fact]
    public async Task With_the_press_filter_a_press_holder_passes_without_any_whole_tenant_right()
    {
        // Whole-tenant view, press design: designing must not carry the whole-tenant view along.
        var grants = new Grants(new() { ["workflow.view"] = ["tenant"], ["workflow.design"] = ["press:7"] });

        var (_, access) = await FilteredAsync(grants, "POST", "/elsa/api/workflow-definitions");

        access.ShouldNotBeNull();
        (access.View.Tenant || access.Design.Tenant || access.Run.Tenant).ShouldBeFalse();
        access.Design.Presses.ShouldBe(["7"]);
    }

    [Fact]
    public async Task With_the_press_filter_whole_tenant_view_reads_runs()
    {
        var grants = new Grants(new() { ["workflow.view"] = ["tenant"] });

        var (_, access) = await FilteredAsync(grants, "GET", "/elsa/api/workflow-instances");

        access.ShouldNotBeNull().View.Tenant.ShouldBeTrue();
    }

    [Theory]
    [InlineData("POST", "/elsa/api/workflow-definitions")]
    [InlineData("POST", "/elsa/api/events/approved/trigger")]
    [InlineData("GET", "/elsa/api/workflow-instances/abc/export")]
    public async Task With_the_press_filter_whole_tenant_view_alone_changes_and_runs_nothing(string method, string path)
    {
        var (status, access) = await FilteredAsync(new Grants(new() { ["workflow.view"] = ["tenant"] }), method, path);

        access.ShouldBeNull();
        status.ShouldBe(403);
    }

    [Fact]
    public async Task With_the_press_filter_a_grant_of_another_scope_opens_nothing()
    {
        var grants = new Grants(new() { ["workflow.view"] = ["category:sports"], ["workflow.run"] = ["unit:abc"] });

        var (status, access) = await FilteredAsync(grants, "GET", "/elsa/api/workflow-instances");

        access.ShouldBeNull();
        status.ShouldBe(403);
    }
}
