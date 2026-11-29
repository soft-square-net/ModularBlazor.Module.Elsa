using Elsa.Studio.Authentication.OpenIdConnect.BlazorWasm.Extensions;
using Elsa.Studio.Authentication.OpenIdConnect.HttpMessageHandlers;
using Elsa.Studio.Authentication.UI.Extensions;
using Elsa.Studio.Contracts;
using Elsa.Studio.Core.BlazorWasm.Extensions;
using Elsa.Studio.Extensions;
using Elsa.Studio.Localization.BlazorWasm.Extensions;
using Elsa.Studio.Localization.Models;
using Elsa.Studio.Models;
using Elsa.Studio.Shell;
using Elsa.Studio.Shell.Extensions;
using Elsa.Studio.Workflows.Designer.Extensions;
using Elsa.Studio.Workflows.Extensions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.JSInterop;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
var configuration = builder.Configuration;
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.RootComponents.RegisterCustomElsaStudioElements();

builder.Services.AddOpenIdConnectAuth(options =>
{
    var section = configuration.GetSection("Authentication:OpenIdConnect");
    section.Bind(options);
    // Binding adds to Elsa Studio's default scopes, which ask for offline_access (a refresh token); this client may not
    // have one. Ask for exactly the configured scopes.
    if (section.GetSection("AuthenticationScopes").Get<string[]>() is { Length: > 0 } scopes)
        options.AuthenticationScopes = scopes;
});
// The identity service issues a token for one tenant, and only to a member of it: that claim is the tenant of every
// call, so no header is needed. The tab's tenant is /studio/elsa/?tenant=acme (tenant.js keeps it across the sign-in
// redirect). Elsa Studio's sign-in options have no extra authorization parameters; .NET's own do.
builder.Services.AddOptions<RemoteAuthenticationOptions<OidcProviderOptions>>().Configure<IJSRuntime>((options, js) =>
{
    var page = (IJSInProcessRuntime)js;
    if (page.Invoke<string?>("elsaStudioTenant") is { Length: > 0 } tenant)
        options.ProviderOptions.AdditionalProviderParameters["tenant"] = tenant;
    // The run viewer is a client of its own: its tokens only read (the module checks the token's client).
    if (page.Invoke<bool>("elsaStudioViewer")) options.ProviderOptions.ClientId = "elsa-viewer";
});

var backend = new BackendApiConfig
{
    // Behind the gateway the API is on the Studio's own origin, so the address may be just its path.
    ConfigureBackendOptions = options =>
    {
        configuration.GetSection("Backend").Bind(options);
        options.Url = new Uri(new Uri(builder.HostEnvironment.BaseAddress), options.Url);
    },
    ConfigureHttpClientBuilder = options => options.AuthenticationHandler = typeof(OidcAuthenticatingApiHttpMessageHandler)
};
builder.Services.AddCore();
builder.Services.AddShell();
builder.Services.AddAuthenticationUI(configuration.GetSection("Authentication:Login"));
builder.Services.AddRemoteBackend(backend);
// Workflows only: no user, secret, diagnostics or dashboard modules, whose APIs the platform does not serve.
builder.Services.AddWorkflowsModule(backend);
builder.Services.AddLocalizationModule(new LocalizationConfig
{
    ConfigureLocalizationOptions = options => configuration.GetSection("Localization").Bind(options)
});

var app = builder.Build();
await app.UseElsaLocalization();
await app.Services.GetRequiredService<IStartupTaskRunner>().RunStartupTasksAsync();
await app.RunAsync();
