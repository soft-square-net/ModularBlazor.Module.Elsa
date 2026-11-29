using Elsa.Studio.Authentication.Abstractions.ComponentProviders;
using Elsa.Studio.Authentication.OpenIdConnect.BlazorWasm.Extensions;
using Elsa.Studio.Authentication.OpenIdConnect.HttpMessageHandlers;
using Elsa.Studio.Authentication.OpenIdConnect.Models;
using Elsa.Studio.Authentication.UI.Extensions;
using Elsa.Studio.Contracts;
using Elsa.Studio.Core.BlazorWasm.Extensions;
using Elsa.Studio.Extensions;
using Elsa.Studio.Localization;
using Elsa.Studio.Localization.BlazorWasm.Extensions;
using Elsa.Studio.Localization.Models;
using Elsa.Studio.Models;
using Elsa.Studio.Shell.Extensions;
using Elsa.Studio.Workflows.Designer.Extensions;
using Elsa.Studio.Workflows.Extensions;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using soft.square.net.ElsaStudio.Host;
using soft.square.net.ElsaStudio.Host.Localization;

// The run viewer is a client of its own, with a scope and an audience of its own: its tokens are good for reading runs
// through Elsa's API and for nothing else on the platform.
const string ViewerClient = "elsa-viewer";
string[] viewerScopes = ["openid", "profile", "email", "elsa.view"];

var builder = WebAssemblyHostBuilder.CreateDefault(args);
var configuration = builder.Configuration;
builder.RootComponents.Add<StudioRoot>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");
builder.RootComponents.RegisterCustomElsaStudioElements();

OidcOptions? signIn = null;
builder.Services.AddOpenIdConnectAuth(options =>
{
    var section = configuration.GetSection("Authentication:OpenIdConnect");
    section.Bind(options);
    // Binding adds to Elsa Studio's default scopes, which ask for offline_access (a refresh token); these clients may
    // not have one. Ask for exactly the configured scopes.
    if (section.GetSection("AuthenticationScopes").Get<string[]>() is { Length: > 0 } scopes)
        options.AuthenticationScopes = scopes;
    signIn = options;
});
// The identity service issues a token for one tenant, and only to a member of it: that claim is the tenant of every
// call, so no header is needed. The tab's tenant is /studio/elsa/?tenant=acme (tenant.js keeps it across the sign-in
// redirect). Elsa Studio's sign-in options have no extra authorization parameters; .NET's own do.
builder.Services.AddOptions<RemoteAuthenticationOptions<OidcProviderOptions>>().Configure<IJSRuntime>((options, js) =>
{
    var page = (IJSInProcessRuntime)js;
    if (page.Invoke<string?>("elsaStudioTenant") is { Length: > 0 } tenant)
        options.ProviderOptions.AdditionalProviderParameters["tenant"] = tenant;
    if (!page.Invoke<bool>("elsaStudioViewer")) return;
    options.ProviderOptions.ClientId = ViewerClient;
    options.ProviderOptions.DefaultScopes.Clear();
    foreach (var scope in viewerScopes) options.ProviderOptions.DefaultScopes.Add(scope);
});
// Elsa Studio sends a signed-out user to "/authentication/login", which is outside the path this app is served under.
builder.Services.AddScoped<IUnauthorizedComponentProvider, UnauthorizedComponentProvider<SignInRedirect>>();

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
// Elsa Studio's localization: its saved culture and MudBlazor's own translations. Its packages carry no translations
// of Studio's texts; the Arabic ones are this host's, given through Elsa Studio's provider.
builder.Services.AddLocalizationModule(new LocalizationConfig
{
    ConfigureLocalizationOptions = options => configuration.GetSection("Localization").Bind(options)
});
builder.Services.AddArabicTexts();

var app = builder.Build();
// The token for the API is asked for with these scopes, which the viewer's client does not have.
if (signIn is not null && ((IJSInProcessRuntime)app.Services.GetRequiredService<IJSRuntime>()).Invoke<bool>("elsaStudioViewer"))
{
    signIn.ClientId = ViewerClient;
    signIn.AuthenticationScopes = viewerScopes;
    signIn.BackendApiScopes = ["elsa.view"];
}
await app.UseElsaLocalization();
// The platform's language, when it says one, over the culture Studio saved. It has to be set before the app runs: the
// satellite resources are loaded for this culture.
var asked = ((IJSInProcessRuntime)app.Services.GetRequiredService<IJSRuntime>()).Invoke<string?>("elsaStudioCulture");
if (PlatformLanguage.Of(asked) is { } language) PlatformLanguage.Apply(language);
await app.Services.GetRequiredService<IStartupTaskRunner>().RunStartupTasksAsync();
await app.RunAsync();
