using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// The press filter, called the way the host calls the module: the permission middleware with the caller's
/// grants, then Elsa's own pipeline and API.
/// </summary>
[Collection(EngineTests.Collection)]
public sealed class PressFilterRuns(PostgresServer postgres, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Caller Admin = new(["tenant"]);
    private static readonly Caller PressA = new(["press:a"]);

    /// <summary>The same scopes for view, design and run.</summary>
    private sealed record Caller(string[] Scopes, string? Client = null) : IAccessScopes
    {
        /// <summary>Scopes per permission, for a caller whose three permissions differ; others have none.</summary>
        public Dictionary<string, string[]>? Per { get; init; }

        public string? UserId => "user";
        public Task<bool> HasPermissionAsync(string permission, CancellationToken ct = default) => Task.FromResult(Scopes.Length > 0);
        public Task<bool> HasPermissionAsync(string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            Task.FromResult(Scopes.Contains("tenant") || resourceScopes.Any(Scopes.Contains));
        public Task<IReadOnlyList<string>> ScopesAsync(string permission, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(Per is null ? Scopes : Per.GetValueOrDefault(permission) ?? []);
        public Task<IReadOnlyCollection<string>> PermissionsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task<bool> UserHasPermissionAsync(string userId, string permission, IReadOnlyCollection<string> resourceScopes, CancellationToken ct = default) =>
            Task.FromResult(false);
    }

    private sealed class TenantOfRequest : ITenantContext
    {
        public TenantInfo? Tenant => new(Tenants.A, Tenants.A, TenantStatus.Active, [], "server", "db");
        public string? ResolvedBy => "claim";
    }

    private sealed record Answer(int Status, string Text)
    {
        public JsonNode Json => JsonNode.Parse(Text)!;
        public string[] DefinitionIds => Json["items"]!.AsArray().Select(i => i!["definitionId"]!.GetValue<string>()).Order().ToArray();
    }

    /// <summary>One engine with the filter on, and a flow of each label, each with one waiting run.</summary>
    private sealed class World : IAsyncDisposable
    {
        public required Replica Replica { get; init; }
        public required IConfiguration Settings { get; init; }
        public required ServiceProvider Host { get; init; }
        public Dictionary<string, string> Instances { get; } = [];
        /// <summary>Content's answers: which posts' runs the caller may see.</summary>
        public required FakeRunRecords Records { get; init; }

        public static async Task<World> StartAsync(PostgresServer postgres, bool runs = false, bool filter = true)
        {
            var settings = new Dictionary<string, string?> { [ElsaPressFilter.Setting] = filter ? "true" : "false" };
            var replica = await Replica.StartAsync(await postgres.NewDatabaseAsync(Ct), new FakePlatform(), new RecordingMessenger(), settings);
            var records = new FakeRunRecords();
            var world = new World
            {
                Records = records,
                Replica = replica,
                Settings = new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
                Host = new ServiceCollection().AddLogging().AddSingleton<ITenantContext, TenantOfRequest>()
                    .AddSingleton<IRunRecordAccess>(records).BuildServiceProvider()
            };
            foreach (var (id, label) in new[] { ("a-flow", "a"), ("b-flow", "b"), ("sys-flow", (string?)null) })
            {
                var saved = await world.SaveAsync(Admin, id, filter ? label : null, publish: true);
                saved.Status.ShouldBeInRange(200, 299, saved.Text);
                if (!runs) continue;
                var run = await world.CallAsync(Admin, "POST", $"/elsa/api/workflow-definitions/{id}/execute", "{}");
                run.Status.ShouldBeInRange(200, 299, run.Text);
                world.Instances[id] = (await world.InstanceIdAsync(id))!;
            }
            return world;
        }

        public async Task<string?> InstanceIdAsync(string definitionId)
        {
            for (var i = 0; i < 100; i++)
            {
                if ((await Replica.InstancesAsync(Tenants.A)).FirstOrDefault(x => x.DefinitionId == definitionId) is { } found)
                    return found.Id;
                await Task.Delay(100, Ct);
            }
            return null;
        }

        /// <summary>The activities as Elsa writes them: write a line, then wait for an event.</summary>
        public async Task<JsonNode> RootAsync(IActivity? activity = null) => JsonNode.Parse(await Replica.InTenantAsync(Tenants.A,
            (services, _) => Task.FromResult(services.GetRequiredService<IActivitySerializer>().Serialize(
                activity ?? new Sequence { Activities = { new WriteLine("line"), new Event("go") } }))))!;

        public async Task<string> ModelAsync(string definitionId, string? label, JsonNode? root = null, string? rowId = null)
        {
            var model = new JsonObject { ["definitionId"] = definitionId, ["name"] = definitionId, ["root"] = root ?? await RootAsync() };
            if (label is not null) model["customProperties"] = new JsonObject { [PressLabel.Property] = label };
            if (rowId is not null) model["id"] = rowId;
            return model.ToJsonString();
        }

        public async Task<Answer> SaveAsync(Caller caller, string definitionId, string? label, bool publish = false,
            JsonNode? root = null, string? rowId = null) =>
            await CallAsync(caller, "POST", "/elsa/api/workflow-definitions",
                $"{{\"model\":{await ModelAsync(definitionId, label, root, rowId)},\"publish\":{(publish ? "true" : "false")}}}");

        public async Task<Answer> CallAsync(Caller caller, string method, string address, string? json = null, bool behindHost = true)
        {
            var parts = address.Split('?', 2);
            var context = new DefaultHttpContext { RequestServices = Host.CreateScope().ServiceProvider };
            List<Claim> claims = [new Claim("sub", "user")];
            if (caller.Client is not null) claims.Add(new Claim("client_id", caller.Client));
            context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("api.test");
            context.Request.Method = method;
            context.Request.Path = parts[0];
            if (parts.Length > 1) context.Request.QueryString = new QueryString("?" + parts[1]);
            if (json is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(json);
                context.Request.Body = new MemoryStream(bytes);
                context.Request.ContentLength = bytes.Length;
                context.Request.ContentType = "application/json";
            }
            var response = new MemoryStream();
            context.Response.Body = response;
            if (behindHost)
                await new ElsaWorkflowPermissionMiddleware(Replica.Engine.InvokeAsync, Settings).InvokeAsync(context, caller);
            else
                await Replica.Engine.InvokeAsync(context);
            return new Answer(context.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
        }

        /// <summary>The stored rows of a definition, to show that a refused call changed nothing.</summary>
        public Task<string> StoredAsync(string definitionId) => Replica.InTenantAsync(Tenants.A, async (services, ct) =>
            string.Join("\n", (await services.GetRequiredService<ElsaPressDefinitions>().VersionsAsync(definitionId, ct))
                .OrderBy(v => v.Version)
                .Select(v => $"{v.Id}|{v.Version}|{v.IsPublished}|{v.IsLatest}|{ElsaPressDefinitions.LabelOf(v)}|{v.Name}|{v.StringData}")));

        public async ValueTask DisposeAsync()
        {
            await Replica.DisposeAsync();
            await Host.DisposeAsync();
        }
    }

    private static readonly string[] Parameters = ["{definitionId}", "{id}", "{*id}", "{version}", "{typeName}", "{fullName}",
        "{activityInstanceId}", "{activityTypeName}", "{propertyName}", "{eventName}", "{taskId}", "{workflowInstanceId}", "{activityId}"];

    [Fact]
    public async Task A_route_that_is_not_listed_is_refused_also_for_a_tenant_admin_and_every_listed_route_exists()
    {
        await using var world = await World.StartAsync(postgres);
        var registered = world.Replica.Engine.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(m => (Method: m, Pattern: e.RoutePattern.RawText!)) ?? [])
            .ToList();

        var known = registered.Select(r => ElsaPressRoutes.Key(r.Method, r.Pattern)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ElsaPressRoutes.All.Keys.Where(k => !known.Contains(k)).ShouldBeEmpty("a listed route that Elsa does not have");

        var unlisted = registered.Where(r => !ElsaPressRoutes.All.ContainsKey(ElsaPressRoutes.Key(r.Method, r.Pattern))).ToList();
        unlisted.ShouldNotBeEmpty();
        foreach (var (method, pattern) in unlisted)
        {
            // A catch-all takes more than one segment; with one, the listed {id} route would be the one that runs.
            var path = "/" + Parameters.Aggregate(pattern.Trim('/'), (p, name) => p.Replace(name, name == "{*id}" ? "1/2" : "1"));
            var answer = await world.CallAsync(Admin, method, path, method is "GET" or "DELETE" ? null : "{}");
            answer.Status.ShouldBe(403, $"{method} {pattern}: {answer.Text}");
            output.WriteLine($"refused: {method} {pattern}");
        }
        output.WriteLine($"{registered.Count} routes, {ElsaPressRoutes.All.Count} listed, {unlisted.Count} refused as unlisted");
    }

    /// <summary>With the press filter off (today's setting) and a tenant admin's grants: only the client differs.</summary>
    [Fact]
    public async Task The_run_viewers_token_reads_a_run_and_is_refused_every_other_route_whatever_its_user_may_do()
    {
        await using var world = await World.StartAsync(postgres, runs: true, filter: false);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        var viewer = new Caller(["tenant"], ElsaViewerGate.ClientId);
        var registered = world.Replica.Engine.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(m => (Method: m, Pattern: e.RoutePattern.RawText!)) ?? [])
            .ToList();

        var known = registered.Select(r => ElsaPressRoutes.Key(r.Method, r.Pattern)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ElsaViewerGate.Routes.Where(k => !known.Contains(k)).ShouldBeEmpty("a viewer route that Elsa does not have");

        var run = world.Instances["a-flow"];
        var definition = "a-flow";
        var before = await world.StoredAsync(definition);
        var refused = registered.Where(r => !ElsaViewerGate.Routes.Contains(ElsaPressRoutes.Key(r.Method, r.Pattern))).ToList();
        foreach (var (method, pattern) in refused)
        {
            // Real ids, so that only the gate stands between the call and what it would do.
            var path = "/" + Parameters.Aggregate(pattern.Trim('/'), (p, name) => p.Replace(name, name switch
            {
                "{definitionId}" => definition,
                "{id}" or "{workflowInstanceId}" => run,
                "{eventName}" => "go",
                "{*id}" => "1/2",
                _ => "1"
            }));
            var answer = await world.CallAsync(viewer, method, path, method is "GET" or "DELETE" ? null : "{}");
            answer.Status.ShouldBe(403, $"{method} {pattern}: {answer.Text}");
            answer.Text.ShouldContain("run viewer", Case.Insensitive, $"{method} {pattern}");
        }
        // A save, which has no id in its address.
        (await world.SaveAsync(viewer, "from-viewer", null, publish: true)).Status.ShouldBe(403);
        (await world.StoredAsync("from-viewer")).ShouldBeEmpty();
        (await world.StoredAsync(definition)).ShouldBe(before);
        var instances = await world.Replica.InstancesAsync(Tenants.A);
        instances.Count.ShouldBe(3);
        instances.ShouldAllBe(i => i.SubStatus == WorkflowSubStatus.Suspended);
        output.WriteLine($"{registered.Count} routes, {ElsaViewerGate.Routes.Count} open to the viewer, {refused.Count} refused");

        var version = before.Split('|')[0];
        foreach (var (method, address, body) in new (string, string, string?)[]
        {
            ("GET", "/elsa/api/descriptors/activities", null),
            ("GET", $"/elsa/api/workflow-definitions/by-id/{version}", null),
            ("GET", $"/elsa/api/workflow-instances/{run}", null),
            ("GET", $"/elsa/api/workflow-instances/{run}/execution-state", null),
            ("POST", $"/elsa/api/workflow-instances/{run}/journal?skip=0&take=100", "{}"),
            ("GET", $"/elsa/api/workflow-instances/{run}/variables", null),
            ("POST", "/elsa/api/activity-executions/report", $"{{\"workflowInstanceId\":\"{run}\",\"activityNodeIds\":[]}}"),
        })
        {
            var answer = await world.CallAsync(viewer, method, address, body);
            answer.Status.ShouldBeInRange(200, 299, $"{method} {address}: {answer.Text}");
        }

        // The same user with the designer's client is not touched by the gate.
        var designer = new Caller(["tenant"], "elsa-studio");
        (await world.SaveAsync(designer, "from-designer", null)).Status.ShouldBeInRange(200, 299);
    }

    /// <summary>
    /// The timeline's diagram flag is a promise about Elsa's API: true exactly where the viewer can read the run and its
    /// workflow, and the activity executions the viewer asks for with a POST, through the permission check and the press
    /// filter. Every mix of view, run and design scopes, on runs of each kind.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_timeline_offers_the_diagram_exactly_where_Elsa_lets_the_viewer_read(bool filter)
    {
        await using var world = await World.StartAsync(postgres, runs: true, filter: filter);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        // A post's run of a tenant-made system workflow: its press is the run's binding's.
        var bound = await world.CallAsync(Admin, "POST", "/elsa/api/workflow-definitions/sys-flow/execute", "{}");
        bound.Status.ShouldBeInRange(200, 299, bound.Text);
        var all = (await world.Replica.InstancesAsync(Tenants.A)).ToDictionary(i => i.Id);
        var boundRun = all.Values.Single(i => i.DefinitionId == "sys-flow" && i.Id != world.Instances["sys-flow"]).Id;
        await world.Replica.InTenantAsync(Tenants.A, (services, ct) =>
            services.GetRequiredService<IRunBindings>().InStoreAsync(Tenants.A, (store, token) => store.AddAsync(
                new RunBindingRow
                {
                    InstanceId = boundRun, RootInstanceId = boundRun, PressId = "a", PostId = 42,
                    DefinitionId = "sys-flow", CreatedAt = DateTimeOffset.UtcNow
                }, token), ct));
        // The timeline answers only a caller who may see the post, so that is whom its flag speaks to.
        world.Records.Visible.Add(("content:post:42", boundRun));
        var runs = world.Instances.Values.Append(boundRun).ToList();
        string[][] choices = [[], ["tenant"], ["press:a"], ["press:b"]];
        var offered = 0;

        foreach (var view in choices)
        foreach (var run in choices)
        foreach (var design in (string[][])[[], ["tenant"]])
        {
            var caller = new Caller([])
                { Per = new() { ["workflow.view"] = view, ["workflow.run"] = run, ["workflow.design"] = design } };
            var access = await PressAccess.OfAsync(caller, Ct);
            foreach (var id in runs)
            {
                var instance = await world.CallAsync(caller, "GET", $"/elsa/api/workflow-instances/{id}");
                var graph = await world.CallAsync(caller, "GET",
                    $"/elsa/api/workflow-definitions/by-id/{all[id].DefinitionVersionId}");
                var report = await world.CallAsync(caller, "POST", "/elsa/api/activity-executions/report",
                    $"{{\"workflowInstanceId\":\"{id}\",\"activityNodeIds\":[]}}");
                var allowed = instance.Status is >= 200 and < 300 && graph.Status is >= 200 and < 300 &&
                              report.Status is >= 200 and < 300;

                var timeline = await world.Replica.InTenantAsync(Tenants.A, (services, ct) =>
                    services.GetRequiredService<RunTimelineReader>().ReadAsync(id, ct, new RunViewer(access, filter)));

                timeline.ShouldNotBeNull().Diagram.ShouldBe(allowed,
                    $"filter {filter}, view [{string.Join(' ', view)}], run [{string.Join(' ', run)}], " +
                    $"design [{string.Join(' ', design)}], {all[id].DefinitionId}{(id == boundRun ? " (bound to a)" : "")}: " +
                    $"run {instance.Status}, workflow {graph.Status}, report {report.Status}");
                if (allowed) offered++;
            }
        }

        offered.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task A_request_without_the_callers_press_scopes_is_refused()
    {
        await using var world = await World.StartAsync(postgres);

        (await world.CallAsync(Admin, "GET", "/elsa/api/workflow-definitions", behindHost: false)).Status.ShouldBe(403);
        // A grant for something else than a press, or the tenant, gives nothing.
        (await world.CallAsync(new Caller(["category:sports"]), "GET", "/elsa/api/workflow-definitions")).Status.ShouldBe(403);
        (await world.CallAsync(new Caller(["category:sports"]), "GET", "/elsa/api/descriptors/activities")).Status.ShouldBe(403);
    }

    [Fact]
    public async Task A_press_admin_cannot_list_read_or_export_another_presses_workflow()
    {
        await using var world = await World.StartAsync(postgres);
        await world.Replica.Engine.ImportShippedAsync(Tenants.A, Ct);
        var otherRow = (await world.StoredAsync("b-flow")).Split('|')[0];

        var list = await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions?versionOptions=Latest&page=0&pageSize=50");
        list.Status.ShouldBeInRange(200, 299, list.Text);
        list.DefinitionIds.ShouldContain("a-flow");
        list.DefinitionIds.ShouldContain("newsroom-run-post");
        list.DefinitionIds.ShouldNotContain("sys-flow");
        list.DefinitionIds.ShouldNotContain("b-flow");
        list.Json["totalCount"]!.GetValue<int>().ShouldBe(list.DefinitionIds.Length);
        list.Text.ShouldNotContain("b-flow");
        // Paging counts what the caller sees: one row a page, and no page holds the other press's.
        var pages = new List<string>();
        for (var page = 0; page < list.DefinitionIds.Length; page++)
            pages.AddRange((await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-definitions?versionOptions=Latest&Page={page}&PageSize=1")).DefinitionIds);
        pages.Order().ShouldBe(list.DefinitionIds);
        // Asking for it by name finds nothing.
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions?versionOptions=Latest&definitionIds=b-flow")).DefinitionIds.ShouldNotContain("b-flow");

        foreach (var (method, address) in new[]
        {
            ("GET", "/elsa/api/workflow-definitions/by-definition-id/b-flow?versionOptions=Latest"),
            ("GET", $"/elsa/api/workflow-definitions/by-id/{otherRow}"),
            ("GET", "/elsa/api/workflow-definitions/b-flow"),
            ("GET", "/elsa/api/workflow-definitions/b-flow/versions"),
            ("GET", "/elsa/api/workflow-definitions/b-flow/export"),
            ("POST", "/elsa/api/workflow-definitions/b-flow/export"),
        })
        {
            var answer = await world.CallAsync(PressA, method, address, method == "POST" ? "{}" : null);
            answer.Status.ShouldBe(404, $"{method} {address}: {answer.Text}");
        }

        foreach (var address in new[] { "/elsa/api/bulk-actions/export/workflow-definitions", "/elsa/api/workflow-definitions/many-by-id?ids=" + otherRow, "/elsa/api/workflow-definitions/a-flow/consumers" })
            (await world.CallAsync(PressA, "GET", address)).Status.ShouldBe(403, address);
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/by-definition-id/a-flow?versionOptions=Latest")).Status.ShouldBeInRange(200, 299);
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/a-flow/export")).Status.ShouldBeInRange(200, 299);
    }

    [Fact]
    public async Task A_press_admin_cannot_change_publish_delete_or_run_another_presses_workflow()
    {
        await using var world = await World.StartAsync(postgres);
        var before = await world.StoredAsync("b-flow");
        var otherRow = before.Split('|')[0];
        var mine = await world.ModelAsync("a-flow", null);
        var theirs = await world.ModelAsync("b-flow", null);

        foreach (var (method, address, body, status) in new (string, string, string?, int)[]
        {
            // save and import over it
            ("POST", "/elsa/api/workflow-definitions", $"{{\"model\":{theirs},\"publish\":true}}", 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/import", theirs, 404),
            ("PUT", "/elsa/api/workflow-definitions/b-flow/import", theirs, 404),
            ("POST", "/elsa/api/workflow-definitions/import", theirs, 404),
            ("POST", "/elsa/api/workflow-definitions/a-flow/import", theirs, 400),
            // a new definition that names the other's version row
            ("POST", "/elsa/api/workflow-definitions", $"{{\"model\":{await world.ModelAsync("a-new", null, rowId: otherRow)}}}", 403),
            ("POST", "/elsa/api/workflow-definitions/a-flow/import", await world.ModelAsync("a-flow", null, rowId: otherRow), 403),
            // publish, retract, revert, delete, run
            ("POST", "/elsa/api/workflow-definitions/b-flow/publish", "{}", 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/retract", "{}", 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/revert/1", "{}", 404),
            ("DELETE", "/elsa/api/workflow-definitions/b-flow", null, 404),
            ("DELETE", "/elsa/api/workflow-definitions/b-flow/version/1", null, 404),
            ("DELETE", $"/elsa/api/workflow-definition-versions/{otherRow}", null, 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/execute", "{}", 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/dispatch", "{}", 404),
            ("POST", "/elsa/api/workflow-definitions/b-flow/bulk-dispatch", "{\"count\":1}", 404),
            ("POST", "/elsa/api/bulk-actions/publish/workflow-definitions/by-definition-ids", "{\"definitionIds\":[\"a-flow\",\"b-flow\"]}", 404),
            ("POST", "/elsa/api/bulk-actions/retract/workflow-definitions/by-definition-ids", "{\"definitionIds\":[\"b-flow\"]}", 404),
            ("POST", "/elsa/api/bulk-actions/delete/workflow-definitions/by-definition-id", "{\"definitionIds\":[\"b-flow\"]}", 404),
            ("POST", "/elsa/api/bulk-actions/delete/workflow-definitions/by-id", $"{{\"ids\":[\"{otherRow}\"]}}", 404),
            // what Elsa would read instead of what was checked
            ("POST", "/elsa/api/workflow-definitions/import?definitionId=b-flow", mine, 400),
            ("POST", "/elsa/api/workflow-definitions?definitionId=b-flow", $"{{\"model\":{mine}}}", 400),
            ("POST", "/elsa/api/bulk-actions/delete/workflow-definitions/by-definition-id?definitionIds=b-flow", "{\"definitionIds\":[\"a-flow\"]}", 400),
            ("POST", "/elsa/api/workflow-definitions/a-flow/execute?instanceId=chosen", "{}", 400),
            ("POST", "/elsa/api/workflow-definitions/a-flow/publish?definitionId=b-flow", "{}", 400),
            ("DELETE", "/elsa/api/workflow-definitions/a-flow?DefinitionId=b-flow", null, 400),
            ("POST", "/elsa/api/workflow-definitions/a-flow/publish", "{\"definitionId\":\"b-flow\"}", 400),
            ("POST", "/elsa/api/workflow-definitions", $"{{\"model\":{mine},\"Model\":{theirs}}}", 400),
            ("POST", "/elsa/api/workflow-definitions/a-flow/import", mine[..^1] + ",\"DefinitionId\":\"b-flow\"}", 400),
        })
        {
            var answer = await world.CallAsync(PressA, method, address, body);
            answer.Status.ShouldBe(status, $"{method} {address}: {answer.Text}");
        }
        (await world.StoredAsync("b-flow")).ShouldBe(before);
        (await world.Replica.InstancesAsync(Tenants.A)).ShouldBeEmpty();

        // Its own it may change, publish, run and delete.
        var save = await world.SaveAsync(PressA, "a-flow", null);
        save.Status.ShouldBeInRange(200, 299, save.Text);
        var publish = await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/a-flow/publish", "{}");
        publish.Status.ShouldBeInRange(200, 299, publish.Text);
        var run = await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/a-flow/execute", "{\"instanceId\":\"chosen-by-the-caller\"}");
        run.Status.ShouldBeInRange(200, 299, run.Text);
        (await world.InstanceIdAsync("a-flow")).ShouldNotBe("chosen-by-the-caller");
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/a-flow/execute")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "DELETE", "/elsa/api/workflow-definitions/a-flow")).Status.ShouldBeInRange(200, 299);
    }

    [Fact]
    public async Task A_press_reads_of_the_system_workflows_only_the_shipped_ones_and_changes_none()
    {
        await using var world = await World.StartAsync(postgres);
        await world.Replica.Engine.ImportShippedAsync(Tenants.A, Ct);
        var before = await world.StoredAsync("sys-flow");
        var row = before.Split('|')[0];

        // The tenant's own system workflow is not there for a press: not to read, export, change or run.
        foreach (var (method, address) in new[]
        {
            ("GET", "/elsa/api/workflow-definitions/by-definition-id/sys-flow?versionOptions=Latest"),
            ("GET", $"/elsa/api/workflow-definitions/by-id/{row}"),
            ("GET", "/elsa/api/workflow-definitions/sys-flow"),
            ("GET", "/elsa/api/workflow-definitions/sys-flow/versions"),
            ("GET", "/elsa/api/workflow-definitions/sys-flow/export"),
            ("POST", "/elsa/api/workflow-definitions/sys-flow/export"),
            ("POST", "/elsa/api/workflow-definitions/sys-flow/publish"),
            ("POST", "/elsa/api/workflow-definitions/sys-flow/retract"),
            ("DELETE", "/elsa/api/workflow-definitions/sys-flow"),
            ("POST", "/elsa/api/workflow-definitions/sys-flow/execute"),
        })
        {
            var answer = await world.CallAsync(PressA, method, address, method == "POST" ? "{}" : null);
            answer.Status.ShouldBe(404, $"{method} {address}: {answer.Text}");
        }
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions?versionOptions=Latest&definitionIds=sys-flow")).DefinitionIds.ShouldBeEmpty();
        (await world.SaveAsync(PressA, "sys-flow", null)).Status.ShouldBe(404);
        (await world.SaveAsync(PressA, "sys-flow", "a")).Status.ShouldBe(404);
        (await world.StoredAsync("sys-flow")).ShouldBe(before);

        // A tenant's workflow does not become a shipped one by carrying the importer's mark.
        var marked = JsonNode.Parse(await world.ModelAsync("marked-flow", PressLabel.System))!;
        marked["customProperties"]!["softsquare.shipped.sha256"] = "0000";
        var saved = await world.CallAsync(Admin, "POST", "/elsa/api/workflow-definitions", $"{{\"model\":{marked.ToJsonString()},\"publish\":true}}");
        saved.Status.ShouldBeInRange(200, 299, saved.Text);
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/by-definition-id/marked-flow?versionOptions=Latest")).Status.ShouldBe(404);

        // A shipped one is read and exported, and not changed or run.
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/by-definition-id/newsroom-run-post?versionOptions=Latest")).Status.ShouldBeInRange(200, 299);
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-definitions/newsroom-run-post/export")).Status.ShouldBeInRange(200, 299);
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/newsroom-run-post/execute", "{}")).Status.ShouldBe(403);

        foreach (var caller in new[] { PressA, Admin })
        {
            (await world.SaveAsync(caller, "newsroom-run-post", null)).Status.ShouldBe(403);
            (await world.CallAsync(caller, "DELETE", "/elsa/api/workflow-definitions/newsroom-run-post")).Status.ShouldBe(403);
            (await world.CallAsync(caller, "POST", "/elsa/api/bulk-actions/delete/workflow-definitions/by-definition-id",
                "{\"definitionIds\":[\"newsroom-run-post\"]}")).Status.ShouldBe(403);
        }
    }

    [Fact]
    public async Task The_label_is_set_by_the_host_and_never_changes()
    {
        await using var world = await World.StartAsync(postgres);

        // Left out, it is kept; another one is refused, for the tenant admin too.
        (await world.SaveAsync(PressA, "a-flow", null)).Status.ShouldBeInRange(200, 299);
        (await world.SaveAsync(Admin, "a-flow", null)).Status.ShouldBeInRange(200, 299);
        foreach (var caller in new[] { PressA, Admin })
        foreach (var label in new[] { "b", PressLabel.System })
            (await world.SaveAsync(caller, "a-flow", label)).Status.ShouldBe(403, label);
        (await world.CallAsync(Admin, "POST", "/elsa/api/workflow-definitions/a-flow/import", await world.ModelAsync("a-flow", "b"))).Status.ShouldBe(403);
        (await world.StoredAsync("a-flow")).Split('\n').ShouldAllBe(row => row.Contains("|a|"));

        // A new one is the author's press's; a press cannot make one for another press or for the system.
        (await world.SaveAsync(PressA, "a-second", null)).Status.ShouldBeInRange(200, 299);
        (await world.StoredAsync("a-second")).ShouldContain("|a|");
        (await world.SaveAsync(PressA, "for-b", "b")).Status.ShouldBe(403);
        (await world.SaveAsync(PressA, "for-all", PressLabel.System)).Status.ShouldBe(403);
        var two = new Caller(["press:a", "press:b"]);
        (await world.SaveAsync(two, "which", null)).Status.ShouldBe(400);
        (await world.SaveAsync(two, "which", "b")).Status.ShouldBeInRange(200, 299);
    }

    [Fact]
    public async Task A_press_admin_sees_no_run_or_log_of_another_presses_or_a_system_workflow()
    {
        await using var world = await World.StartAsync(postgres, runs: true);
        var mine = world.Instances["a-flow"];
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);

        var list = await world.CallAsync(PressA, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50");
        list.Status.ShouldBeInRange(200, 299, list.Text);
        list.DefinitionIds.ShouldBe(["a-flow"]);
        list.Json["totalCount"]!.GetValue<int>().ShouldBe(1);
        var posted = await world.CallAsync(PressA, "POST", "/elsa/api/workflow-instances", "{\"page\":0,\"pageSize\":50}");
        posted.Status.ShouldBeInRange(200, 299, posted.Text);
        posted.DefinitionIds.ShouldBe(["a-flow"]);

        foreach (var hidden in new[] { world.Instances["b-flow"], world.Instances["sys-flow"] })
        {
            var record = await world.Replica.InTenantAsync(Tenants.A, async (services, ct) =>
                (await services.GetRequiredService<IActivityExecutionStore>().FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = hidden }, ct)).First());
            foreach (var (method, address, body, status) in new (string, string, string?, int)[]
            {
                ("GET", $"/elsa/api/workflow-instances/{hidden}", null, 404),
                ("GET", $"/elsa/api/workflow-instances/{hidden}/execution-state", null, 404),
                ("GET", $"/elsa/api/workflow-instances/{hidden}/journal", null, 404),
                ("POST", $"/elsa/api/workflow-instances/{hidden}/journal?skip=0&take=100", "{}", 404),
                ("GET", $"/elsa/api/workflow-instances/{hidden}/journal/{record.ActivityId}", null, 404),
                ("GET", $"/elsa/api/workflow-instances/{hidden}/variables", null, 404),
                ("GET", $"/elsa/api/activity-executions/list?WorkflowInstanceId={hidden}&ActivityNodeId={record.ActivityNodeId}", null, 404),
                ("GET", $"/elsa/api/activity-executions/count?WorkflowInstanceId={hidden}&ActivityNodeId={record.ActivityNodeId}", null, 404),
                ("GET", $"/elsa/api/activity-execution-summaries/list?WorkflowInstanceId={hidden}&ActivityNodeId={record.ActivityNodeId}", null, 404),
                ("GET", $"/elsa/api/activity-executions/by-id?id={record.Id}", null, 404),
                ("GET", $"/elsa/api/activity-executions/{record.Id}", null, 404),
                ("POST", "/elsa/api/activity-executions/report", $"{{\"workflowInstanceId\":\"{hidden}\",\"activityNodeIds\":[\"{record.ActivityNodeId}\"]}}", 404),
                // two names for one thing, or a second one in the body
                ("GET", $"/elsa/api/activity-executions/list?WorkflowInstanceId={mine}&workflowInstanceId={hidden}", null, 400),
                ("GET", $"/elsa/api/workflow-instances/{mine}?id={hidden}", null, 400),
                ("POST", $"/elsa/api/workflow-instances/{mine}/journal", $"{{\"id\":\"{hidden}\"}}", 400),
                // acting on runs, and anything that reaches runs without naming a press
                ("DELETE", $"/elsa/api/workflow-instances/{hidden}", null, 403),
                ("POST", $"/elsa/api/cancel/workflow-instances/{hidden}", "{}", 403),
                ("GET", $"/elsa/api/workflow-instances/{hidden}/export", null, 403),
                ("POST", $"/elsa/api/workflow-instances/{hidden}/variables", "{}", 403),
                ("POST", "/elsa/api/bulk-actions/delete/workflow-instances/by-id", $"{{\"ids\":[\"{hidden}\"]}}", 403),
                ("POST", "/elsa/api/events/go/trigger", "{}", 403),
                ("POST", "/elsa/api/bookmarks/resume", "{}", 403),
                ("POST", "/elsa/api/tasks/x/complete", "{}", 403),
                ("POST", "/newsroom/dry-run", "{\"postId\":1}", 403),
            })
            {
                var answer = await world.CallAsync(PressA, method, address, body);
                answer.Status.ShouldBe(status, $"{method} {address}: {answer.Text}");
            }
            // Elsa takes a GET's values from a body too: it gets none.
            var smuggled = await world.CallAsync(PressA, "GET",
                $"/elsa/api/activity-executions/list?WorkflowInstanceId={mine}&ActivityNodeId={record.ActivityNodeId}",
                $"{{\"workflowInstanceId\":\"{hidden}\"}}");
            smuggled.Text.ShouldNotContain(hidden);
        }

        // Its own run's viewer works.
        foreach (var address in new[] { $"/elsa/api/workflow-instances/{mine}", $"/elsa/api/workflow-instances/{mine}/execution-state", $"/elsa/api/workflow-instances/{mine}/journal", $"/elsa/api/workflow-instances/{mine}/variables" })
        {
            var answer = await world.CallAsync(PressA, "GET", address);
            answer.Status.ShouldBeInRange(200, 299, $"{address}: {answer.Text}");
        }
        (await world.Replica.InstancesAsync(Tenants.A)).Count.ShouldBe(3);

        // The tenant admin sees every press's workflow and run.
        var all = await world.CallAsync(Admin, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50");
        all.DefinitionIds.ShouldBe(["a-flow", "b-flow", "sys-flow"]);
        foreach (var (definitionId, id) in world.Instances)
        {
            (await world.CallAsync(Admin, "GET", $"/elsa/api/workflow-instances/{id}")).Status.ShouldBeInRange(200, 299);
            (await world.CallAsync(Admin, "GET", $"/elsa/api/workflow-definitions/by-definition-id/{definitionId}?versionOptions=Latest")).Status.ShouldBeInRange(200, 299);
        }
        var definitions = await world.CallAsync(Admin, "GET", "/elsa/api/workflow-definitions?versionOptions=Latest");
        definitions.DefinitionIds.ShouldContain("b-flow");
    }

    [Fact]
    public async Task A_runs_own_press_label_decides_who_sees_it_whatever_workflow_it_runs()
    {
        await using var world = await World.StartAsync(postgres, runs: true);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        var bindings = world.Replica.Engine.Services.GetRequiredService<IRunBindings>();
        // The system default running for press a's post, and press a's own workflow running for press b's.
        foreach (var (definitionId, press) in new[] { ("sys-flow", "a"), ("a-flow", "b") })
            await bindings.InStoreAsync(Tenants.A, (store, ct) => store.AddAsync(new RunBindingRow
            {
                InstanceId = world.Instances[definitionId], RootInstanceId = world.Instances[definitionId],
                ProjectId = Guid.NewGuid(), PostId = 1, PressId = press, SectionId = Guid.NewGuid(),
                DefinitionId = definitionId, CreatedAt = DateTimeOffset.UtcNow
            }, ct), Ct);

        var list = await world.CallAsync(PressA, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50");

        // Post runs are in no press's list, its own included; a-flow's run is press b's now.
        list.Status.ShouldBeInRange(200, 299, list.Text);
        list.DefinitionIds.ShouldBe([]);
        list.Json["totalCount"]!.GetValue<int>().ShouldBe(0);
        var system = world.Instances["sys-flow"];
        world.Records.Visible.Add(("content:post:1", system));
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{system}")).Status.ShouldBeInRange(200, 299);
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{system}/journal")).Status.ShouldBeInRange(200, 299);
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{world.Instances["a-flow"]}")).Status.ShouldBe(404);
        // The run is the press's; the tenant's own workflow behind it stays out of reach, run or not.
        var row = (await world.StoredAsync("sys-flow")).Split('|')[0];
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-definitions/by-id/{row}")).Status.ShouldBe(404);
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/sys-flow/execute", "{}")).Status.ShouldBe(404);
    }

    /// <summary>Every call that reads one run, for a run and one of its activity records.</summary>
    private static (string Method, string Address, string? Body)[] RunReads(string run, ActivityExecutionRecord record) =>
    [
        ("GET", $"/elsa/api/workflow-instances/{run}", null),
        ("GET", $"/elsa/api/workflow-instances/{run}/execution-state", null),
        ("GET", $"/elsa/api/workflow-instances/{run}/journal", null),
        ("POST", $"/elsa/api/workflow-instances/{run}/journal?skip=0&take=100", "{}"),
        ("GET", $"/elsa/api/workflow-instances/{run}/journal/{record.ActivityId}", null),
        ("GET", $"/elsa/api/workflow-instances/{run}/variables", null),
        ("GET", $"/elsa/api/activity-executions/list?WorkflowInstanceId={run}&ActivityNodeId={record.ActivityNodeId}", null),
        ("GET", $"/elsa/api/activity-executions/count?WorkflowInstanceId={run}&ActivityNodeId={record.ActivityNodeId}", null),
        ("GET", $"/elsa/api/activity-execution-summaries/list?WorkflowInstanceId={run}&ActivityNodeId={record.ActivityNodeId}", null),
        ("GET", $"/elsa/api/activity-executions/by-id?id={record.Id}", null),
        ("GET", $"/elsa/api/activity-executions/{record.Id}", null),
        ("POST", "/elsa/api/activity-executions/report",
            $"{{\"workflowInstanceId\":\"{run}\",\"activityNodeIds\":[\"{record.ActivityNodeId}\"]}}"),
    ];

    private static Task<ActivityExecutionRecord> RecordOfAsync(World world, string run) =>
        world.Replica.InTenantAsync(Tenants.A, async (services, ct) =>
            (await services.GetRequiredService<IActivityExecutionStore>()
                .FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = run }, ct)).First());

    private static Task BindToPostAsync(World world, string run, string definitionId, int postId, string? root = null) =>
        world.Replica.Engine.Services.GetRequiredService<IRunBindings>().InStoreAsync(Tenants.A, (store, ct) =>
            store.AddAsync(new RunBindingRow
            {
                InstanceId = run, RootInstanceId = root ?? run, ProjectId = Guid.NewGuid(), PostId = postId, PressId = "a",
                SectionId = Guid.NewGuid(), DefinitionId = definitionId, CreatedAt = DateTimeOffset.UtcNow
            }, ct), Ct);

    /// <summary>
    /// A post's run takes the press's right and Content's yes, on every call that reads it. Content is asked about the
    /// post's main run; a yes about another post or run opens nothing, and a yes that goes away closes the run at once.
    /// </summary>
    [Fact]
    public async Task A_press_reads_a_posts_run_only_while_it_may_see_the_post()
    {
        await using var world = await World.StartAsync(postgres, runs: true);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        // Post 42's main run, and a content's run of it that runs the tenant's own system workflow.
        var main = world.Instances["a-flow"];
        var content = world.Instances["sys-flow"];
        await BindToPostAsync(world, main, "a-flow", 42);
        await BindToPostAsync(world, content, "sys-flow", 42, root: main);
        var records = new Dictionary<string, ActivityExecutionRecord>
        {
            [main] = await RecordOfAsync(world, main), [content] = await RecordOfAsync(world, content)
        };

        async Task ExpectAsync(Caller caller, bool opens, string because)
        {
            foreach (var (run, record) in records)
            foreach (var (method, address, body) in RunReads(run, record))
            {
                var answer = await world.CallAsync(caller, method, address, body);
                if (opens) answer.Status.ShouldBeInRange(200, 299, $"{because}: {method} {address}: {answer.Text}");
                else answer.Status.ShouldBe(404, $"{because}: {method} {address}: {answer.Text}");
            }
        }

        await ExpectAsync(PressA, false, "Content has not said yes");
        // Yes to another post, to this post with the content's own run id, and under another module's name.
        world.Records.Visible.Add(("content:post:41", main));
        world.Records.Visible.Add(("content:post:42", content));
        world.Records.Visible.Add(("other:post:42", main));
        await ExpectAsync(PressA, false, "a yes about something else");

        world.Records.Visible.Add(("content:post:42", main));
        await ExpectAsync(PressA, true, "the press sees the post");
        world.Records.Asked.ShouldContain("content:post:42");
        // Seeing the post adds nothing to the workflow right: not another press's, and no acting on the run.
        await ExpectAsync(new Caller(["press:b"]), false, "another press");
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{main}/export")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "POST", $"/elsa/api/cancel/workflow-instances/{main}", "{}")).Status.ShouldBe(403);

        // Visible or not, no post's run is listed or counted.
        var list = await world.CallAsync(PressA, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50");
        list.Status.ShouldBeInRange(200, 299, list.Text);
        list.DefinitionIds.ShouldBe([]);
        list.Json["totalCount"]!.GetValue<int>().ShouldBe(0);

        world.Records.Visible.Remove(("content:post:42", main));
        await ExpectAsync(PressA, false, "the access is gone");

        // The right for the whole tenant is not held to posts: Content is not asked, and the list is whole.
        var before = world.Records.Asked.Count;
        await ExpectAsync(Admin, true, "the whole tenant");
        (await world.CallAsync(Admin, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50"))
            .DefinitionIds.ShouldBe(["a-flow", "b-flow", "sys-flow"]);
        world.Records.Asked.Count.ShouldBe(before);
    }

    /// <summary>A run without a post has nothing to ask about: the press's right alone decides, as before.</summary>
    [Fact]
    public async Task A_run_without_a_post_stays_with_its_press_and_Content_is_not_asked()
    {
        await using var world = await World.StartAsync(postgres, runs: true);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        var run = world.Instances["a-flow"];
        var record = await RecordOfAsync(world, run);

        foreach (var (method, address, body) in RunReads(run, record))
            (await world.CallAsync(PressA, method, address, body)).Status.ShouldBeInRange(200, 299, $"{method} {address}");

        world.Records.Asked.ShouldBeEmpty();
        (await world.CallAsync(PressA, "GET", "/elsa/api/workflow-instances?page=0&pageSize=50"))
            .DefinitionIds.ShouldBe(["a-flow"]);
    }

    [Fact]
    public async Task A_new_workflow_cannot_take_over_the_runs_an_earlier_one_left()
    {
        await using var world = await World.StartAsync(postgres, runs: true);
        await world.Replica.WaitUntilSuspendedAsync(Tenants.A, world.Instances.Count);
        // The definition goes and its run stays, as after a store-level removal.
        await world.Replica.InTenantAsync(Tenants.A, (services, ct) =>
            services.GetRequiredService<IWorkflowDefinitionStore>()
                .DeleteAsync(new WorkflowDefinitionFilter { DefinitionId = "b-flow" }, ct));
        (await world.Replica.InstancesAsync(Tenants.A)).ShouldContain(i => i.DefinitionId == "b-flow");

        var hidden = world.Instances["b-flow"];
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{hidden}")).Status.ShouldBe(404);
        (await world.SaveAsync(PressA, "b-flow", "a")).Status.ShouldBe(403);
        (await world.SaveAsync(Admin, "b-flow", "a")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "GET", $"/elsa/api/workflow-instances/{hidden}")).Status.ShouldBe(404);
    }

    [Fact]
    public async Task No_workflow_may_call_a_web_address_and_a_press_uses_only_steps_that_stay_in_its_run()
    {
        await using var world = await World.StartAsync(postgres);

        var offered = await world.CallAsync(Admin, "GET", "/elsa/api/descriptors/activities");
        offered.Status.ShouldBeInRange(200, 299);
        offered.Text.ShouldContain("Elsa.WriteLine");
        offered.Text.ShouldNotContain("Elsa.SendHttpRequest");
        offered.Text.ShouldNotContain("Elsa.HttpEndpoint");

        static JsonNode Wrapped(string type) => JsonNode.Parse(
            "{\"id\":\"s\",\"type\":\"Elsa.Sequence\",\"version\":1,\"activities\":[" +
            "{\"id\":\"i\",\"type\":\"Elsa.Sequence\",\"version\":1,\"activities\":[" +
            $"{{\"id\":\"x\",\"type\":\"{type}\",\"version\":1}}]}}]}}")!;

        foreach (var type in new[] { "Elsa.SendHttpRequest", "Elsa.FlowSendHttpRequest", "Elsa.HttpEndpoint", "Elsa.DownloadHttpFile", "Elsa.WriteHttpResponse" })
        foreach (var caller in new[] { Admin, PressA })
        {
            var saved = await world.SaveAsync(caller, "calls-out", caller == Admin ? null : "a", root: Wrapped(type));
            saved.Status.ShouldBe(403, saved.Text);
            saved.Text.ShouldContain("web addresses");
            var imported = await world.CallAsync(caller, "POST", "/elsa/api/workflow-definitions/import",
                await world.ModelAsync("calls-out", caller == Admin ? null : "a", Wrapped(type)));
            imported.Status.ShouldBe(403, imported.Text);
        }
        (await world.StoredAsync("calls-out")).ShouldBeEmpty();
        // Something this installation does not run at all.
        (await world.SaveAsync(Admin, "unknown", null, root: Wrapped("Acme.DoAnything"))).Status.ShouldBe(403);

        foreach (var activity in new IActivity[] { new PublishEvent { EventName = new("go") }, new DispatchWorkflow(), new ExecuteWorkflow(), new RunTask("t") })
        {
            var root = await world.RootAsync(new Sequence { Activities = { activity } });
            var saved = await world.SaveAsync(PressA, "reaches-out", "a", root: root);
            saved.Status.ShouldBe(403, $"{activity.Type}: {saved.Text}");
        }
        var newsroom = await world.SaveAsync(PressA, "reaches-out", "a", root: Wrapped("SoftSquare.Newsroom.PublishPost"));
        newsroom.Status.ShouldBe(403, newsroom.Text);
        (await world.StoredAsync("reaches-out")).ShouldBeEmpty();

        // A press's workflow keeps to the press's steps whoever saves it.
        var publishing = await world.RootAsync(new Sequence { Activities = { new PublishEvent { EventName = new("go") } } });
        (await world.SaveAsync(Admin, "a-with-event", "a", root: publishing)).Status.ShouldBe(403);
        (await world.StoredAsync("a-with-event")).ShouldBeEmpty();

        // Such a step stored without the filter (it was off then) is not put into effect, by the press or the tenant.
        await world.Replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var publisher = services.GetRequiredService<IWorkflowDefinitionPublisher>();
            var definition = await publisher.NewAsync(cancellationToken: ct);
            definition.DefinitionId = "a-with-event";
            definition.Name = "a-with-event";
            definition.MaterializerName = JsonWorkflowMaterializer.MaterializerName;
            definition.StringData = publishing.ToJsonString();
            definition.CustomProperties = new Dictionary<string, object> { [PressLabel.Property] = "a" };
            await publisher.SaveDraftAsync(definition, ct);
            return true;
        });
        (await world.CallAsync(Admin, "POST", "/elsa/api/workflow-definitions/a-with-event/publish", "{}")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/a-with-event/publish", "{}")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions/a-with-event/execute", "{}")).Status.ShouldBe(403);
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions", "{\"model\":{\"definitionId\":\"a-with-event\",\"name\":\"x\"},\"publish\":true}")).Status.ShouldBe(403);

        // The generic question is not for a press: its author would write it and pick who is asked.
        (await world.SaveAsync(PressA, "reaches-out", "a", root: Wrapped("SoftSquare.Platform.AskUser"))).Status.ShouldBe(403);
        // The run activities act on the run's own post only, so a press may use them.
        foreach (var activity in new IActivity[] { new RunFilePost(), new RunContentTask(), new AskToPublish(), new AskToHandIn() })
        {
            var guarded = await world.SaveAsync(PressA, "a-guarded-" + activity.GetType().Name, "a",
                root: await world.RootAsync(new Sequence { Activities = { activity } }));
            guarded.Status.ShouldBeInRange(200, 299, $"{activity.GetType().Name}: {guarded.Text}");
        }

        // A reusable workflow would be offered to every press.
        var reusable = JsonNode.Parse(await world.ModelAsync("a-reusable", "a"))!.AsObject();
        reusable["options"] = new JsonObject { ["usableAsActivity"] = true };
        (await world.CallAsync(PressA, "POST", "/elsa/api/workflow-definitions", $"{{\"model\":{reusable.ToJsonString()}}}")).Status.ShouldBe(403);
    }
}

internal static class PressWaits
{
    public static async Task WaitUntilSuspendedAsync(this Replica replica, string tenant, int count)
    {
        for (var i = 0; i < 300; i++)
        {
            if ((await replica.InstancesAsync(tenant)).Count(x => x.SubStatus == WorkflowSubStatus.Suspended) >= count) return;
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
        throw new TimeoutException("The runs did not reach their wait.");
    }
}
