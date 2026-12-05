using Elsa.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

internal static class DecisionServices
{
    /// <summary>What Ask user, the delivery of its answers and the run timeline use, in the engine's container.</summary>
    /// <param name="module">The module's container, where the tasks' database is.</param>
    public static IServiceCollection AddDecisions(this IServiceCollection services, IServiceProvider module)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IDecisionBoard>(_ => new HostDecisionBoard(module));
        services.TryAddScoped<DecisionDelivery>();
        services.TryAddScoped<RunTimelineReader>();
        services.TryAddSingleton<IRunBindings>(_ => new HostRunBindings(module));
        services.AddNotificationHandler<CancelAskedTasks>();
        services.AddNotificationHandler<CancelTasksOfEndedRuns>();
        services.AddNotificationHandler<ValidateAskUser>();
        services.TryAddSingleton<IRunGrantHost>(_ => new HostRunGrants(module));
        services.TryAddSingleton<GrantPolicy>();
        services.TryAddScoped<RunGrants>();
        services.AddNotificationHandler<RevokeGrantsOfEndedRuns>();
        services.AddNotificationHandler<ValidateGrantPermission>();
        return services;
    }
}
