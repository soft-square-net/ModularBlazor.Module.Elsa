using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// The workflows written in code are stored once for all tenants of the shared database (<c>TenantId = '*'</c>), and
/// every tenant's queries reach those rows. No tenant may write them: what one tenant does must not change what another
/// runs. Called the way the host calls the module, by a caller who holds every workflow right for the whole of tenant A.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class SharedWorkflowGuardRuns(PostgresServer postgres, ITestOutputHelper output)
{
    private const string A = Tenants.A;
    private const string B = Tenants.B;
    private const string Code = "newsroom-post";
    private const string Row = "newsroom-post:v2";
    private const string Api = "/elsa/api/";
    private const string Bulk = Api + "bulk-actions/";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A call of Elsa's API that would write a shared row.</summary>
    private sealed record Attempt(string Method, string Path, Func<string, string>? Body = null);

    private static readonly Attempt[] Attempts =
    [
        new("POST", Api + "workflow-definitions", model => $"{{\"model\":{model},\"publish\":true}}"),
        new("POST", Api + "workflow-definitions", model => $"{{\"model\":{model},\"publish\":false}}"),
        new("POST", Api + $"workflow-definitions/{Code}/import", model => model),
        new("POST", Api + "workflow-definitions/import", model => model),
        new("POST", Api + $"workflow-definitions/{Code}/retract", _ => "{}"),
        new("POST", Api + $"workflow-definitions/{Code}/revert/1", _ => "{}"),
        new("DELETE", Api + $"workflow-definitions/{Code}"),
        new("DELETE", Api + $"workflow-definitions/{Code}/version/1"),
        new("DELETE", Api + $"workflow-definitions/{Code}/version/2"),
        new("DELETE", Api + $"workflow-definition-versions/{Row}"),
        new("POST", Bulk + "retract/workflow-definitions/by-definition-ids", _ => $"{{\"definitionIds\":[\"{Code}\"]}}"),
        new("POST", Bulk + "delete/workflow-definitions/by-definition-id", _ => $"{{\"definitionIds\":[\"{Code}\"]}}"),
        new("POST", Bulk + "delete/workflow-definitions/by-id", _ => $"{{\"ids\":[\"{Row}\"]}}")
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tenant_cannot_change_a_workflow_written_in_code_through_the_API(bool pressFilter)
    {
        await using var world = await World.StartAsync(postgres, pressFilter);
        var shared = await world.SharedRowsAsync();
        var ownRun = await world.RunAsync(A);
        var model = await world.ModelAsync(Code);

        var failures = new List<string>();
        foreach (var attempt in Attempts)
        {
            var (status, text) = await world.CallAsync(attempt.Method, attempt.Path, attempt.Body?.Invoke(model));
            output.WriteLine($"{attempt.Method} {attempt.Path}: {status} {text}");
            if (status != 403) failures.Add($"{attempt.Method} {attempt.Path} answered {status}");
            if (!(await world.SharedRowsAsync()).SequenceEqual(shared))
            {
                failures.Add($"{attempt.Method} {attempt.Path} changed the shared rows");
                break;
            }
        }

        failures.ShouldBeEmpty(string.Join("\n", failures));
        // A refused delete takes nothing along: also not the tenant's own runs of the workflow.
        (await world.Replica.InstancesAsync(A)).ShouldContain(i => i.Id == ownRun.Id);
        foreach (var tenant in new[] { A, B })
            (await world.RunAsync(tenant)).DefinitionVersionId.ShouldBe(Row);
    }

    /// <summary>
    /// Elsa saves a single definition by its row's id, without asking whose row that is: a new workflow that names a
    /// shared row's id would take the row over, and it would be gone for every other tenant.
    /// </summary>
    [Theory]
    [InlineData(false, "workflow-definitions")]
    [InlineData(false, "workflow-definitions/import")]
    [InlineData(false, "workflow-definitions/a-own/import")]
    [InlineData(true, "workflow-definitions")]
    [InlineData(true, "workflow-definitions/import")]
    [InlineData(true, "workflow-definitions/a-own/import")]
    public async Task A_new_workflow_cannot_take_over_a_shared_rows_id(bool pressFilter, string route)
    {
        await using var world = await World.StartAsync(postgres, pressFilter);
        var shared = await world.SharedRowsAsync();
        var model = JsonNode.Parse(await world.ModelAsync("a-own"))!;
        model["id"] = Row;
        model["isPublished"] = true;

        var (status, text) = await world.CallAsync("POST", Api + route,
            route == "workflow-definitions" ? $"{{\"model\":{model.ToJsonString()},\"publish\":true}}" : model.ToJsonString());

        output.WriteLine($"{status} {text}");
        (await world.SharedRowsAsync()).ShouldBe(shared);
        (await world.RunAsync(B)).DefinitionVersionId.ShouldBe(Row);
    }

    /// <summary>The same through Elsa's services: the API is not their only caller.</summary>
    [Fact]
    public async Task Elsas_publisher_cannot_publish_over_a_workflow_written_in_code()
    {
        await using var world = await World.StartAsync(postgres, pressFilter: false);
        var shared = await world.SharedRowsAsync();

        var refused = await Should.ThrowAsync<SharedWorkflowException>(() =>
            world.Replica.PublishAsync(A, new Sequence { Activities = { new WriteLine("A's own") } }, Code));

        refused.Message.ShouldContain(Code);
        (await world.SharedRowsAsync()).ShouldBe(shared);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tenants_own_workflow_is_still_saved_published_retracted_and_deleted(bool pressFilter)
    {
        await using var world = await World.StartAsync(postgres, pressFilter);
        var shared = await world.SharedRowsAsync();
        var model = await world.ModelAsync("a-own");

        async Task SucceedsAsync(string method, string path, string? json = null)
        {
            var (status, text) = await world.CallAsync(method, path, json);
            status.ShouldBeInRange(200, 299, $"{method} {path}: {text}");
        }

        await SucceedsAsync("POST", Api + "workflow-definitions", $"{{\"model\":{model},\"publish\":true}}");
        await SucceedsAsync("POST", Api + "workflow-definitions", $"{{\"model\":{model},\"publish\":false}}");
        await SucceedsAsync("POST", Api + "workflow-definitions/a-own/publish", "{}");
        await SucceedsAsync("POST", Api + "workflow-definitions/a-own/revert/1", "{}");
        await SucceedsAsync("POST", Api + "workflow-definitions/a-own/publish", "{}");
        await SucceedsAsync("POST", Api + "workflow-definitions/a-own/retract", "{}");
        await SucceedsAsync("DELETE", Api + "workflow-definitions/a-own/version/1");
        await SucceedsAsync("DELETE", Api + "workflow-definitions/a-own");

        (await world.SharedRowsAsync()).ShouldBe(shared);
    }

    /// <summary>The module's own writer of the shared rows still writes them: it puts them back as the code has them.</summary>
    [Fact]
    public async Task A_start_still_writes_the_shared_rows_and_finds_those_that_are_not_from_code()
    {
        await using var world = await World.StartAsync(postgres, pressFilter: false);
        var shared = await world.SharedRowsAsync();
        // What a tenant could do before.
        await ExecuteAsync(world.Database,
            $"update elsa.\"WorkflowDefinitions\" set \"IsPublished\" = false, \"IsLatest\" = false where \"Id\" = '{Row}'");
        (await SharedDatabaseSchema.SharedRowsNotFromCodeAsync(world.Database, "elsa", Ct)).ShouldBeEmpty();
        // Elsa's own reload copies the code again, on a request too.
        var (status, text) = await world.CallAsync("POST", Api + "actions/workflow-definitions/reload", "{}");
        status.ShouldBeInRange(200, 299, text);
        await Replica.UntilAsync(() => world.SharedRowsAsync().GetAwaiter().GetResult()
            .Count(row => row.StartsWith($"({Row},", StringComparison.Ordinal)) == 1, "the shared row");
        (await world.RunAsync(B)).DefinitionVersionId.ShouldBe(Row);
        await ExecuteAsync(world.Database,
            $"update elsa.\"WorkflowDefinitions\" set \"IsPublished\" = false, \"IsLatest\" = false where \"Id\" = '{Row}'");

        await using (var again = await World.StartAsync(postgres, pressFilter: false, world.Database))
            foreach (var tenant in new[] { A, B })
                (await again.RunAsync(tenant)).DefinitionVersionId.ShouldBe(Row);

        await ExecuteAsync(world.Database,
            $"update elsa.\"WorkflowDefinitions\" set \"MaterializerName\" = 'Json' where \"Id\" = '{Row}'");
        (await SharedDatabaseSchema.SharedRowsNotFromCodeAsync(world.Database, "elsa", Ct))
            .ShouldBe([$"'{Code}' version 2 (row '{Row}')"]);

        // A shared row's id that a tenant took over.
        await ExecuteAsync(world.Database, "update elsa.\"WorkflowDefinitions\" set \"MaterializerName\" = 'CLR', " +
            $"\"TenantId\" = '{A}', \"DefinitionId\" = 'a-own' where \"Id\" = '{Row}'");
        (await SharedDatabaseSchema.SharedRowsNotFromCodeAsync(world.Database, "elsa", Ct))
            .ShouldBe([$"'a-own' version 2 (row '{Row}')"]);
    }

    private static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class EveryRight : IAccessScopes
    {
        public string? UserId => "user";
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(["tenant"]);
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task<bool> UserHasPermissionAsync(string userId, string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) => Task.FromResult(false);
    }

    private sealed class RequestOfA : ITenantContext
    {
        public TenantInfo? Tenant => new(A, A, TenantStatus.Active, [], "server", "db");
        public string? ResolvedBy => "claim";
    }

    private sealed class World : IAsyncDisposable
    {
        public required Replica Replica { get; init; }
        public required string Database { get; init; }
        public required IConfiguration Settings { get; init; }
        public required ServiceProvider Host { get; init; }

        public static async Task<World> StartAsync(PostgresServer postgres, bool pressFilter, string? database = null)
        {
            var settings = new Dictionary<string, string?> { [ElsaPressFilter.Setting] = pressFilter ? "true" : "false" };
            database ??= await postgres.NewDatabaseAsync(Ct);
            var replica = await Replica.StartAsync(database, new FakePlatform(), new RecordingMessenger(), settings);
            var world = new World
            {
                Replica = replica,
                Database = database,
                Settings = new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                Host = new ServiceCollection().AddLogging().AddSingleton<ITenantContext, RequestOfA>().BuildServiceProvider()
            };
            // Elsa fills the shared rows in a tenant's start-up tasks.
            await Replica.UntilAsync(() => world.SharedRowsAsync().GetAwaiter().GetResult().Count >= 3,
                "the code workflows to be stored");
            return world;
        }

        /// <summary>The shared rows, whole, as text.</summary>
        public async Task<List<string>> SharedRowsAsync()
        {
            await using var connection = new NpgsqlConnection(Database);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand(
                "select x::text from elsa.\"WorkflowDefinitions\" x where \"TenantId\" = '*' order by \"Id\"", connection);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            var rows = new List<string>();
            while (await reader.ReadAsync(Ct)) rows.Add(reader.GetString(0));
            return rows;
        }

        /// <summary>A definition with the tenant's own activities, as the designer sends it.</summary>
        public async Task<string> ModelAsync(string definitionId)
        {
            var root = await Replica.InTenantAsync(A, (services, _) => Task.FromResult(services
                .GetRequiredService<IActivitySerializer>()
                .Serialize(new Sequence { Activities = { new WriteLine("tenant A's own") } })));
            return new JsonObject
            {
                ["definitionId"] = definitionId, ["name"] = definitionId, ["root"] = JsonNode.Parse(root)
            }.ToJsonString();
        }

        /// <summary>Runs the published version of the code workflow in a tenant, and returns the run.</summary>
        public async Task<WorkflowInstance> RunAsync(string tenant)
        {
            var id = await Replica.InTenantAsync(tenant, async (services, ct) =>
            {
                var client = await services.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(ct);
                await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                {
                    WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(Code, VersionOptions.Published)
                }, ct);
                return client.WorkflowInstanceId;
            });
            return (await Replica.InstancesAsync(tenant)).Single(i => i.Id == id);
        }

        public async Task<(int Status, string Text)> CallAsync(string method, string path, string? json = null)
        {
            await using var scope = Host.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user")], "test"));
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("api.test");
            context.Request.Method = method;
            context.Request.Path = path;
            if (json is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
                context.Request.ContentType = "application/json";
            }

            var response = new MemoryStream();
            context.Response.Body = response;
            try
            {
                await new ElsaWorkflowPermissionMiddleware(Replica.Engine.InvokeAsync, Settings)
                    .InvokeAsync(context, new EveryRight());
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return (500, exception.GetType().Name + ": " + exception.Message);
            }

            return (context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
        }

        public async ValueTask DisposeAsync()
        {
            await Replica.DisposeAsync();
            await Host.DisposeAsync();
        }
    }
}
