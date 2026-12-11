using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>The open decision tasks of the tenant against a real database: open only, overdue filter, order, paging.</summary>
[Collection(EngineTests.Collection)]
public class DecisionListRuns(PostgresServer server) : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Replica _replica = null!;

    public async ValueTask InitializeAsync() =>
        _replica = await Replica.StartAsync(await server.NewDatabaseAsync(Ct), new FakePlatform(), new RecordingMessenger());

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
