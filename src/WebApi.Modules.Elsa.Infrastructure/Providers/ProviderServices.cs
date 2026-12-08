using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

internal static class ProviderServices
{
    /// <summary>What providers' activities, notices and default workflows use, in the engine's container.</summary>
    /// <param name="module">The module's container, where the tenant's tables are.</param>
    public static IServiceCollection AddProviders(this IServiceCollection services, IServiceProvider module)
    {
        // Redirects are not followed: the domain's token goes to the declared route and nowhere else.
        services.AddHttpClient(ProviderHttp.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ProviderSettings>();
        services.AddSingleton<ProviderHttp>();
        services.AddSingleton<ProviderDirectory>();
        services.AddSingleton<ProviderSyncState>();
        services.TryAddSingleton<IProviderBoard>(_ => new HostProviderBoard(module));
        services.TryAddSingleton<Problems.IProblemBoard>(_ => new Problems.HostProblemBoard(module));
        services.AddScoped<IActivityProvider, ProviderActivityProvider>();
        services.AddScoped<RecordRuns>();
        services.AddScoped<RecordApproversClient>();
        services.AddScoped<ProviderSync>();
        services.AddNotificationHandler<ValidateProviderSteps>();
        // A run of a Content post tells the post's studio, live, that it moved.
        services.TryAddSingleton<RecordTopics>();
        services.AddNotificationHandler<NudgeRecordOfSavedRuns>();
        return services;
    }
}
