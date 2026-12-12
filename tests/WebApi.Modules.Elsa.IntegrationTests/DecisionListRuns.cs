using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>The open decision tasks of the tenant against a real database: open only, overdue filter, order, paging.</summary>
[Collection(EngineTests.Collection)]
public class DecisionListRuns(PostgresServer server) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Replica _replica = null!;
    private string _database = null!;

    public async ValueTask InitializeAsync()
    {
        _database = await server.NewDatabaseAsync(Ct);
        _replica = await Replica.StartAsync(_database, new FakePlatform(), new RecordingMessenger());
    }

    public async ValueTask DisposeAsync() => await _replica.DisposeAsync();

    private Task AskAsync(string id, DateTimeOffset? due, bool cancel = false) =>
        _replica.InTenantAsync(Tenants.A, async (services, ct) =>
        {
            var board = services.GetRequiredService<IDecisionBoard>();
            await board.InStoreAsync(Tenants.A, async (store, token) =>
            {
                await store.CreateAsync(new NewDecisionTask(id, "run-" + id, "flow", "act-" + id,
                    new DecisionQuestion(new Dictionary<string, string> { ["en"] = "Q " + id }, []),
                    DecisionAssignee.User("olive"), due), token);
                if (cancel) await store.CancelAsync(id, token);
                return 0;
            }, ct);
            return 0;
        });

    private Task<(IReadOnlyList<DecisionTaskRow> Rows, int Total)> PageAsync(bool overdue, int skip = 0, int take = 25) =>
        _replica.InTenantAsync(Tenants.A, (services, ct) =>
            services.GetRequiredService<IDecisionBoard>().InStoreAsync(Tenants.A,
                (store, token) => store.OpenPageAsync(overdue, DateTimeOffset.UtcNow, skip, take, token), ct));

    /// <summary>
    /// The route as a host serves it: its services come from the module's container, not the engine's, which is the
    /// only one that holds <see cref="IDecisionBoard"/>.
    /// </summary>
    private async Task<DecisionRuns.Api> StartApiAsync(string? scope)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, DecisionRuns.HeaderUser>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddDecisionTables(_database);
        builder.Services.AddSingleton<IAccessScopes>(new DecisionRuns.Holder(scope));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use((context, next) =>
        {
            context.RequestServices.GetRequiredService<ScopeTenant>()
                .Use(new Tenants().Find(context.Request.Headers["X-Tenant"].ToString())!, "header");
            return next(context);
        });
        new DecisionListEndpoints().AddRoutes(app);
        await app.StartAsync(Ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new DecisionRuns.Api(app, new HttpClient { BaseAddress = new Uri(address + "/") });
    }

    [Theory]
    [InlineData("tenant", HttpStatusCode.OK)]
    [InlineData("press:a", HttpStatusCode.NotFound)]
    [InlineData(null, HttpStatusCode.NotFound)]
    public async Task The_route_lists_the_open_tasks_for_whoever_may_manage_runs(string? scope, HttpStatusCode expected)
    {
        await AskAsync("late", DateTimeOffset.UtcNow.AddHours(-2));
        await AskAsync("soon", DateTimeOffset.UtcNow.AddHours(2));
        await using var api = await StartApiAsync(scope);

        var answer = await api.GetAsync("decisions?overdue=true", "olive");

        answer.Status.ShouldBe(expected, answer.Text);
        answer.NoStore.ShouldBeTrue();
        if (expected != HttpStatusCode.OK) return;
        var page = JsonSerializer.Deserialize<DecisionListPage>(answer.Text, JsonSerializerOptions.Web)!;
        page.Total.ShouldBe(1);
        page.Items.ShouldHaveSingleItem().Id.ShouldBe("late");
    }

    [Fact]
    public async Task Open_tasks_are_listed_by_due_time_with_the_undated_last_and_answered_ones_left_out()
    {
        await AskAsync("late", DateTimeOffset.UtcNow.AddHours(-2));
        await AskAsync("soon", DateTimeOffset.UtcNow.AddHours(2));
        await AskAsync("undated", null);
        await AskAsync("gone", DateTimeOffset.UtcNow.AddHours(-5), cancel: true);

        var (rows, total) = await PageAsync(overdue: false);
        rows.Select(r => r.Id).ShouldBe(["late", "soon", "undated"]);
        total.ShouldBe(3);

        var (late, lateTotal) = await PageAsync(overdue: true);
        late.Select(r => r.Id).ShouldBe(["late"]);
        lateTotal.ShouldBe(1);

        var (second, all) = await PageAsync(overdue: false, skip: 1, take: 1);
        second.Select(r => r.Id).ShouldBe(["soon"]);
        all.ShouldBe(3);
    }
}
