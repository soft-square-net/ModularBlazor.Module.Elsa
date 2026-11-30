using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

/// <summary>
/// The tenant's decision tasks as the engine's container reaches them: each call is a unit of work of its own, in a
/// tenant scope of the module's container, where the database and the outbox are.
/// </summary>
public interface IDecisionBoard
{
    Task<T> InStoreAsync<T>(string tenantId, Func<DecisionStore, CancellationToken, Task<T>> work, CancellationToken ct);

    /// <summary>
    /// What a run's journal says about who a record's approvers rule tells (<see cref="AskedApprovers.Rule"/>), read from
    /// the tenant's grants. Never fails the step.
    /// </summary>
    Task<string> ToldAsync(string tenantId, string rule, CancellationToken ct);
}

internal sealed class HostDecisionBoard(IServiceProvider module) : IDecisionBoard
{
    public async Task<T> InStoreAsync<T>(string tenantId, Func<DecisionStore, CancellationToken, Task<T>> work,
        CancellationToken ct)
    {
        await using var scope = module.CreateTenantScope(tenantId);
        return await work(scope.ServiceProvider.GetRequiredService<DecisionStore>(), ct);
    }

    public async Task<string> ToldAsync(string tenantId, string rule, CancellationToken ct)
    {
        try
        {
            await using var scope = module.CreateTenantScope(tenantId);
            return await RecordApproverRules.ToldAsync(rule, scope.ServiceProvider.GetRequiredService<IGrantStore>(),
                scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow(), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            module.GetService<ILoggerFactory>()?.CreateLogger<HostDecisionBoard>()
                .LogWarning(exception, "Who is told first about an approval could not be read for tenant {Tenant}.", tenantId);
            return "Who is told first could not be read.";
        }
    }
}

internal static class DecisionBoardExtensions
{
    public static Task<DecisionTaskRow?> FindAsync(this IDecisionBoard board, string tenantId, string id, CancellationToken ct) =>
        board.InStoreAsync(tenantId, (store, token) => store.FindAsync(id, token), ct);

    public static Task<bool> CancelAsync(this IDecisionBoard board, string tenantId, string id, CancellationToken ct) =>
        board.InStoreAsync(tenantId, (store, token) => store.CancelAsync(id, token), ct);
}
