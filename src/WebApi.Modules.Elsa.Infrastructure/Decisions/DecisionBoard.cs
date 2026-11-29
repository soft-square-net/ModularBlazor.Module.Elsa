using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Tenancy;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// The tenant's decision tasks as the engine's container reaches them: each call is a unit of work of its own, in a
/// tenant scope of the module's container, where the database and the outbox are.
/// </summary>
public interface IDecisionBoard
{
    Task<T> InStoreAsync<T>(string tenantId, Func<DecisionStore, CancellationToken, Task<T>> work, CancellationToken ct);
}

internal sealed class HostDecisionBoard(IServiceProvider module) : IDecisionBoard
{
    public async Task<T> InStoreAsync<T>(string tenantId, Func<DecisionStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<DecisionStore>(), ct);
    }
}

internal static class DecisionBoardExtensions
{
    public static Task<DecisionTaskRow?> FindAsync(this IDecisionBoard board, string tenantId, string id, CancellationToken ct) =>
        board.InStoreAsync(tenantId, (store, token) => store.FindAsync(id, token), ct);

    public static Task<bool> CancelAsync(this IDecisionBoard board, string tenantId, string id, CancellationToken ct) =>
        board.InStoreAsync(tenantId, (store, token) => store.CancelAsync(id, token), ct);
}
