using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using soft.square.net.WebApi.Contracts;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>Optional Elsa runtime module; install only in a dedicated workflow pool or enable in an all-in-one host.</summary>
public sealed class ElsaModule : IRuntimeModule, IModulePipeline
{
    public ModuleManifest Manifest { get; } = new("elsa", "Elsa Workflows", "0.1.0", "elsa")
    {
        Description = "Optional Elsa workflow engine for newsroom automation.",
        HotUnload = false,
        Subscriptions = [.. NewsroomEventTypes.Subscriptions],
        // The questions Ask user puts to people, as "My work" lists and opens them.
        WorkItemTypes =
        [
            new(DecisionTasks.WorkItemType)
            {
                PagePattern = DecisionTasks.PagePattern("elsa"),
                ClosedStates = [DecisionTasks.AnsweredState, DecisionTasks.CancelledState],
                Titles = new Dictionary<string, string> { ["en"] = "Decision", ["ar"] = "قرار" },
                StateTitles = new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    [DecisionTasks.OpenState] = new Dictionary<string, string> { ["en"] = "Waiting for an answer", ["ar"] = "بانتظار الإجابة" },
                    [DecisionTasks.AnsweredState] = new Dictionary<string, string> { ["en"] = "Answered", ["ar"] = "أُجيب" },
                    [DecisionTasks.CancelledState] = new Dictionary<string, string> { ["en"] = "Withdrawn", ["ar"] = "مسحوب" }
                }
            }
        ],
        DefaultSettings = new Dictionary<string, string?>
        {
            ["Elsa:Schema"] = "elsa",
            ["Elsa:RunMigrations"] = "true",
            ["Elsa:Newsroom:RecheckInterval"] = "00:05:00", // a waiting activity looks again at least this often
            ["Elsa:Newsroom:SettleDelay"] = "00:00:02",
            ["Elsa:Newsroom:RetryDelay"] = "00:00:30",
            ["Elsa:Newsroom:TimerSweepInterval"] = "00:01:00",
            ["Elsa:Newsroom:TimerSweepGrace"] = "00:00:30",
            ["Elsa:Newsroom:ContentRole"] = "writer",
            ["Elsa:Newsroom:ManagerDelay"] = "00:05:00",
            ["Elsa:Newsroom:ReviewerRole"] = "", // set only where the workflow owns assignment (Content)
            ["Elsa:Newsroom:ReviewerDelay"] = "00:05:00",
            ["Elsa:Decisions:SweepInterval"] = "00:00:30", // answers not yet heard, and questions nobody waits for
            ["Elsa:Decisions:RetryAfter"] = "00:00:10",
            ["Elsa:Decisions:Grace"] = "00:05:00",
            // The modules asked whether a caller may see a record's run (GET /api/elsa/runs/{id}/timeline).
            ["Elsa:Timeline:RecordModules"] = "content"
        },
        Permissions =
        [
            new("workflow.view", "View tenant workflows and executions."),
            new("workflow.design", "Design and publish tenant workflows."),
            new("workflow.run", "Start and manage tenant workflows.")
        ]
    };

    // Only what the host's module container can hold. Elsa itself lives in ElsaEngine's own container.
    public void ConfigureServices(IServiceCollection services, IConfiguration settings)
    {
        services.AddSingleton(settings);
        services.AddSingleton(provider => new ElsaEngine(provider, settings));
        services.AddSingleton<ITenantInitializer, ElsaTenantInitializer>();
        services.AddHostedService<ElsaEngineService>(); // first: the sweeper starts after the engine
        services.AddHostedService<TimerSweeperService>();
        services.AddHostedService<DecisionSweeperService>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<DecisionStore>();
        services.AddScoped<DecisionService>();

        // The events that start and resume workflows, with their inbox in each tenant's database.
        services.AddTenantDbContext<WorkflowEventsDbContext>();
        // After AddTenantDbContext: tenant initializers run in registration order, so the schema is migrated first.
        services.AddIntegrationEvents<WorkflowEventsDbContext>(options => options.Source = "elsa");
        foreach (var pattern in NewsroomEventTypes.Subscriptions)
            services.AddIntegrationHandler<NewsroomEventHandler>(pattern);
    }

    public void ConfigurePipeline(IApplicationBuilder app)
    {
        app.UseMiddleware<ElsaWorkflowPermissionMiddleware>();
        var engine = app.ApplicationServices.GetRequiredService<ElsaEngine>();
        app.Run(engine.InvokeAsync);
    }

    public void ConfigureEndpoint(IEndpointConventionBuilder endpoint) => endpoint.RequireAuthorization();
}
