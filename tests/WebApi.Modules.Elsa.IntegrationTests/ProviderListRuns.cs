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
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>
/// <c>GET /api/elsa/providers</c> as a host serves it: its services come from the module's container, not from an
/// engine's, which is the only one that holds the provider directory.
/// </summary>
public sealed partial class ProviderRuns
{
    /// <summary>One provider the catalog has and one it does not, so the answer has both an item and a problem.</summary>
    private static Dictionary<string, string?> ListedWithAMissingOne()
    {
        var settings = Listed();
        settings["Elsa:Providers:hr"] = $"{FakeProviders.Module},payroll";
        return settings;
    }

    private static async Task<DecisionRuns.Api> StartProviderApiAsync(IElsaRunner engine, ITenantDirectory tenants,
        string? scope)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddAuthentication("test")
            .AddScheme<AuthenticationSchemeOptions, DecisionRuns.HeaderUser>("test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(engine);
        builder.Services.AddScoped<ScopeTenant>();
        builder.Services.AddScoped<ITenantContext>(services => services.GetRequiredService<ScopeTenant>());
        builder.Services.AddSingleton<IAccessScopes>(new DecisionRuns.Holder(scope));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use((context, next) =>
        {
            context.RequestServices.GetRequiredService<ScopeTenant>()
                .Use(tenants.Find(context.Request.Headers["X-Tenant"].ToString())!, "header");
            return next(context);
        });
        new ProviderListEndpoints().AddRoutes(app);
        await app.StartAsync(Ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new DecisionRuns.Api(app, new HttpClient { BaseAddress = new Uri(address + "/") });
    }

    private static ProviderPage PageOf(DecisionRuns.Answer answer)
    {
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Text);
        answer.NoStore.ShouldBeTrue();
        return JsonSerializer.Deserialize<ProviderPage>(answer.Text, JsonSerializerOptions.Web)!;
    }

    private static void ShouldListLeave(ProviderPage page)
    {
        page.Items.ShouldHaveSingleItem()
            .ShouldBe(new ProviderItem(FakeProviders.Domain, FakeProviders.Module, "1.0.0"));
        page.Problems.ShouldHaveSingleItem().ShouldContain("'payroll'");
    }

    [Theory]
    [InlineData("tenant", HttpStatusCode.OK)]
    [InlineData("press:a", HttpStatusCode.NotFound)]
    [InlineData(null, HttpStatusCode.NotFound)]
    public async Task TheRouteListsTheProvidersTheEngineKnows(string? scope, HttpStatusCode expected)
    {
        await StartEngineAsync(settings => settings["Elsa:Providers:hr"] = ListedWithAMissingOne()["Elsa:Providers:hr"]);
        await using var api = await StartProviderApiAsync(_replica.Engine, new Tenants(), scope);

        var answer = await api.GetAsync("providers", "olive");

        answer.Status.ShouldBe(expected, answer.Text);
        if (expected == HttpStatusCode.OK) ShouldListLeave(PageOf(answer));
    }

    [Fact]
    public async Task TheRouteAsksTheEngineOfTheCallersTenant()
    {
        var cluster = await TenantCluster.CreateAsync(postgres, "acme", "globex");
        await using var replica = await TenantReplica.StartAsync(cluster, overrides: ListedWithAMissingOne(),
            configureServices: services => services.AddHttpClient("workflow-providers")
                .ConfigurePrimaryHttpMessageHandler(() => _providers),
            configureHost: services => services.AddSingleton<IGrantStore>(_grants));
        await using var api = await StartProviderApiAsync(replica.Engines, cluster.Directory, "tenant");

        ShouldListLeave(PageOf(await api.GetAsync("providers", "olive", "acme")));
        ShouldListLeave(PageOf(await api.GetAsync("providers", "olive", "globex")));

        // The provider is withdrawn and only acme's engine reads the catalog again: each answer is its own engine's.
        _providers.Active = false;
        await replica.InAsync("acme", (services, ct) => services.GetRequiredService<ProviderSync>().SyncAsync(ct));

        PageOf(await api.GetAsync("providers", "olive", "acme")).Items.ShouldBeEmpty();
        ShouldListLeave(PageOf(await api.GetAsync("providers", "olive", "globex")));
    }

    [Fact]
    public async Task ATenantThatCannotHaveWorkflowsIsToldWhy()
    {
        var cluster = await TenantCluster.CreateAsync(postgres);
        cluster.Directory.Put(new TenantInfo("initech", "initech", TenantStatus.Active, [], "mssql", "t_initech"));
        using var host = TenantReplica.Host(cluster);
        await using var engines = new ElsaTenantEngines(host, TenantReplica.Settings(overrides: Listed()));
        await using var api = await StartProviderApiAsync(engines, cluster.Directory, "tenant");

        var page = PageOf(await api.GetAsync("providers", "olive", "initech"));

        page.Items.ShouldBeEmpty();
        page.Problems.ShouldHaveSingleItem().ShouldContain("PostgreSQL");
    }
}
