using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using soft.square.net.WebApi.Contracts;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Data;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>Optional Elsa runtime module; install only in a dedicated workflow pool or enable in an all-in-one host.</summary>
public sealed class ElsaModule : IRuntimeModule, IModulePipeline
{
    public ModuleManifest Manifest { get; } = new("elsa", "Elsa Workflows", "0.1.0", "elsa")
    {
        Description = "Optional Elsa workflow engine for newsroom automation.",
        HotUnload = false,
        // The newsroom's events, and every module's workflow notices. A notice proves nothing: each is confirmed.
        Subscriptions = [.. NewsroomEventTypes.Subscriptions, WorkflowSignal.Pattern],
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
            },
            // A workflow problem, as the tenant's named contacts get it.
            new(ProblemStore.WorkItemType)
            {
                PagePattern = "workflow-problems/{id}",
                ClosedStates = [ProblemStore.ClosedItem],
                Titles = new Dictionary<string, string> { ["en"] = "Workflow problem", ["ar"] = "مشكلة في سير العمل" },
                StateTitles = new Dictionary<string, IReadOnlyDictionary<string, string>>
                {
                    [ProblemStore.OpenItem] = new Dictionary<string, string> { ["en"] = "Open", ["ar"] = "مفتوحة" },
                    [ProblemStore.ClosedItem] = new Dictionary<string, string> { ["en"] = "Over", ["ar"] = "انتهت" }
                }
            }
        ],
        DefaultSettings = new Dictionary<string, string?>
        {
            ["Elsa:Schema"] = "elsa",
            ["Elsa:RunMigrations"] = "true",
            // On: each tenant's workflows in its own database (PostgreSQL only), one engine each. Off: one engine on
            // ConnectionStrings:elsa for all tenants.
            [ElsaTenantEngines.Setting] = "false",
            // On: a fail-closed check in front of Elsa's API by each workflow's and run's press, and no web request
            // activities. Off: the whole API needs the right for the whole tenant.
            [ElsaPressFilter.Setting] = "false",
            // On: POST /api/elsa/newsroom/test-start starts a post run's workflow by hand.
            [TestStartEndpoint.Setting] = "false",
            ["Elsa:Newsroom:RecheckInterval"] = "00:05:00", // a waiting activity looks again at least this often
            ["Elsa:Newsroom:SettleDelay"] = "00:00:02",
            ["Elsa:Newsroom:RetryDelay"] = "00:00:30",
            ["Elsa:Newsroom:TimerSweepInterval"] = "00:01:00",
            ["Elsa:Newsroom:TimerSweepGrace"] = "00:00:30",
            ["Elsa:Newsroom:ContentRole"] = "writer",
            ["Elsa:Newsroom:ManagerDelay"] = "00:05:00",
            ["Elsa:Newsroom:LeadAfter"] = "01:00:00", // a late task: its shift's leads hear this long after it was due
            ["Elsa:Newsroom:ManagerAfter"] = "04:00:00", // and the unit's manager this long after
            ["Elsa:Newsroom:ReassignAfter"] = "", // set a time to give a late content task to someone else on shift; empty: never
            ["Elsa:Newsroom:ReviewerRole"] = "", // set only where the workflow owns assignment (Content)
            ["Elsa:Newsroom:ReviewerDelay"] = "00:05:00",
            // Which modules may provide steps and notices to a business domain is listed in Elsa:Providers:{domain}
            // (module ids, comma separated). Nothing is listed here: only an administrator lists a module.
            [ProviderSettings.PollSetting] = "00:00:30", // how often the provider catalog is read again
            [ProviderActivity.RetrySetting] = "00:00:30", // a provider's step that cannot go on tries again
            [ProviderActivity.RecheckSetting] = "00:05:00", // a wait for a signal looks again at least this often
            // The permissions a workflow's "Grant permission" step may grant. Never platform, grant-management,
            // workflow or impersonation permissions, whatever is listed.
            [GrantPolicy.Setting] = GrantPolicy.Default,
            ["Elsa:Decisions:SweepInterval"] = "00:00:30", // answers not yet heard, and questions nobody waits for
            ["Elsa:Decisions:RetryAfter"] = "00:00:10",
            ["Elsa:Decisions:Grace"] = "00:05:00",
            // A step or a start stuck this long is a workflow problem; the sweep also finds failed runs and approvals
            // nobody may give.
            [ProblemSweep.AfterSetting] = "00:15:00",
            [ProblemSweeperService.IntervalSetting] = "00:00:30",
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
        // The engines first: the sweepers start after them.
        var perTenant = ElsaTenantEngines.Enabled(settings);
        if (perTenant)
        {
            services.AddSingleton(provider => new ElsaTenantEngines(provider, settings));
            services.AddSingleton<IElsaRunner>(provider => provider.GetRequiredService<ElsaTenantEngines>());
            services.AddHostedService(provider => provider.GetRequiredService<ElsaTenantEngines>());
        }
        else
        {
            services.AddSingleton(provider => new ElsaEngine(provider, settings));
            services.AddSingleton<IElsaRunner>(provider => provider.GetRequiredService<ElsaEngine>());
            services.AddSingleton<ITenantInitializer, ElsaTenantInitializer>();
            services.AddHostedService<ElsaEngineService>();
        }
        services.AddHostedService<TimerSweeperService>();
        services.AddHostedService<DecisionSweeperService>();
        services.AddHostedService<ProblemSweeperService>();
        services.AddScoped<ProblemStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<DecisionStore>();
        services.AddScoped<DecisionService>();
        services.AddScoped<RunBindingStore>();
        services.AddScoped<RunGrantStore>();
        services.AddScoped<ProviderStore>();
        services.AddHostedService<ProviderSyncService>();
        services.AddSingleton<IElsaStudio>(provider =>
            new GatewayElsaStudio(settings, provider.GetRequiredService<TimeProvider>()));

        // The events that start and resume workflows, with their inbox in each tenant's database.
        services.AddTenantDbContext<WorkflowEventsDbContext>();
        // After AddTenantDbContext: tenant initializers run in registration order, so the schema is migrated first.
        services.AddIntegrationEvents<WorkflowEventsDbContext>(options => options.Source = "elsa");
        foreach (var pattern in NewsroomEventTypes.Subscriptions)
            services.AddIntegrationHandler<NewsroomEventHandler>(pattern);
        services.AddIntegrationHandler<WorkflowSignalHandler>(WorkflowSignal.Pattern);
        // Last, so that the tenant's other tables are there when its engine starts.
        if (perTenant) services.AddSingleton<ITenantInitializer, ElsaTenantEngineInitializer>();
        // After the engine: it needs the tables and the engine.
        services.AddSingleton<ITenantInitializer, ProviderTenantInitializer>();
    }

    public void ConfigurePipeline(IApplicationBuilder app)
    {
        app.UseMiddleware<ElsaWorkflowPermissionMiddleware>();
        var services = app.ApplicationServices;
        app.Run(services.GetService<ElsaTenantEngines>() is { } engines
            ? engines.InvokeAsync
            : services.GetRequiredService<ElsaEngine>().InvokeAsync);
    }

    public void ConfigureEndpoint(IEndpointConventionBuilder endpoint) => endpoint.RequireAuthorization();
}
