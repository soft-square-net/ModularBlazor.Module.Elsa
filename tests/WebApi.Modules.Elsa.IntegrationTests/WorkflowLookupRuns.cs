using Elsa.Workflows.Activities;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Lookups;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// <c>elsa.workflows</c>' source, read through the engine the way the host calls it: in the module's request scope, as
/// the request's tenant and caller. One database for all tenants, so only Elsa's tenant filter keeps them apart.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class WorkflowLookupRuns(PostgresServer postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_tenant_lists_its_own_published_workflows_and_never_another_tenants()
    {
        await using var replica = await StartAsync();
        await replica.PublishAsync(Tenants.A, new WriteLine("a"), "a-only");
        await replica.PublishAsync(Tenants.B, new WriteLine("b"), "b-only");

        var a = await LoadAsync(replica, Tenants.A, ["tenant"]);
        var b = await LoadAsync(replica, Tenants.B, ["tenant"]);

        a.Select(r => r.DefinitionId).ShouldContain("a-only");
        a.Select(r => r.DefinitionId).ShouldNotContain("b-only");
        b.Select(r => r.DefinitionId).ShouldContain("b-only");
        b.Select(r => r.DefinitionId).ShouldNotContain("a-only");
        a.Single(r => r.DefinitionId == "a-only").ShouldSatisfyAllConditions(
            r => r.Name.ShouldBe("a-only"), r => r.Live.ShouldBeTrue(), r => r.System.ShouldBeFalse());
        // One row per definition, whatever its versions.
        a.Select(r => r.DefinitionId).ShouldBeUnique();
    }

    [Fact]
    public async Task Without_a_tenant_wide_view_right_nothing_is_listed()
    {
        await using var replica = await StartAsync();
        await replica.PublishAsync(Tenants.A, new WriteLine("a"), "a-only");

        // The press filter is off: a press's right reads nothing of Elsa's API, so the lookup lists nothing either.
        (await LoadAsync(replica, Tenants.A, ["press:daily"])).ShouldBeEmpty();
        (await LoadAsync(replica, Tenants.A, [])).ShouldBeEmpty();
    }

    private async Task<Replica> StartAsync() =>
        await Replica.StartAsync(await postgres.NewDatabaseAsync(Ct), new FakePlatform(), new RecordingMessenger());

    private static Task<IReadOnlyList<WorkflowLookupRow>> LoadAsync(Replica replica, string tenant, string[] scopes) =>
        WorkflowLookupRows.LoadAsync(new ModuleScope(replica, tenant, scopes), listing: true, Ct);

    /// <summary>What the module's request scope gives the source.</summary>
    private sealed class ModuleScope(Replica replica, string tenant, string[] scopes) : IServiceProvider
    {
        public object? GetService(Type type) =>
            type == typeof(ITenantContext) ? new TenantOfRequest(tenant)
            : type == typeof(IAccessScopes) ? new Caller(scopes)
            : type == typeof(IElsaRunner) ? replica.Engine
            : type == typeof(IConfiguration) ? replica.Settings
            : null;
    }

    private sealed class TenantOfRequest(string tenant) : ITenantContext
    {
        public TenantInfo? Tenant => new(tenant, tenant, TenantStatus.Active, [], "server", "db");
        public string? ResolvedBy => "claim";
    }

    private sealed record Caller(string[] Scopes) : IAccessScopes
    {
        public string? UserId => "user";
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(Scopes.Length > 0);
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            Task.FromResult(Scopes.Contains("tenant") || resourceScopes.Any(Scopes.Contains));
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Scopes);
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task<bool> UserHasPermissionAsync(string userId, string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            Task.FromResult(false);
    }
}
