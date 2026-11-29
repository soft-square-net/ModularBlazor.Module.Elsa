using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;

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
        });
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
        });
        var context = new DefaultHttpContext();

        await middleware.InvokeAsync(context, null!); // no grant is even looked up

        context.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        reached.ShouldBeFalse();
    }
}
