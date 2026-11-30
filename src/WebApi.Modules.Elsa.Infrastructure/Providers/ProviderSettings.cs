using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Contracts.Workflows;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>A service client and its secret, from the host's configuration.</summary>
internal sealed record ServiceClient(string Id, string Secret)
{
    public override string ToString() => Id; // never the secret
}

/// <summary>
/// What decides whether a provider is used.
/// <list type="bullet">
/// <item><b>The listing</b>, <c>Elsa:Providers:{domain}</c>: the module ids, comma separated, that an administrator lets
/// work in the domain. Empty unless set: nothing is the default. It is a setting of this module, which only a platform
/// operator (<c>platform.modules.manage</c>) or the host's own configuration writes; no other module's manifest reaches
/// it, and no route of this module and nothing in a workflow writes it.</item>
/// <item><b>The identity</b>, <c>Workflows:Domains:{domain}:ClientId</c> and <c>:ClientSecret</c>, which the host alone
/// hands to this module. There is no other client to fall back to.</item>
/// </list>
/// </summary>
internal sealed class ProviderSettings(IConfiguration settings)
{
    public const string ListingSection = "Elsa:Providers";
    public const string PollSetting = "Elsa:ProviderPollInterval";
    private const string Domains = "Workflows:Domains";
    private const string CatalogReaderSection = "Workflows:CatalogReader";
    private const string NewsroomClient = "elsa-workflows";

    public string ApiBaseUrl => (settings["Elsa:PlatformApiBaseUrl"] ?? "http://localhost:5080").TrimEnd('/');

    public string? IdentityAuthority => settings["Elsa:IdentityAuthority"]?.TrimEnd('/');

    public TimeSpan PollInterval =>
        settings.GetValue(PollSetting, TimeSpan.FromSeconds(30)) is var interval && interval > TimeSpan.Zero
            ? interval
            : TimeSpan.FromSeconds(30);

    /// <summary>Whether an administrator listed any module for any domain. If none, nothing here sends anything.</summary>
    public bool AnyListed => settings.GetSection(ListingSection).GetChildren().Any(s => ListedFor(s.Key).Count > 0);

    /// <summary>The domains with a listed module. The newsroom is never one: it has its own compiled activities.</summary>
    public IReadOnlyList<string> ListedDomains => settings.GetSection(ListingSection).GetChildren()
        .Select(s => s.Key.ToLowerInvariant()).Where(d => ListedFor(d).Count > 0).Order(StringComparer.Ordinal).ToList();

    public IReadOnlySet<string> ListedFor(string domain) =>
        domain.Contains(':') || domain.Equals(WorkflowDomain.Newsroom, StringComparison.OrdinalIgnoreCase)
            ? new HashSet<string>()
            : (settings[$"{ListingSection}:{domain}"] ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.Ordinal);

    public bool IsListed(string domain, string module) => ListedFor(domain).Contains(module);

    /// <summary>Whether the module is listed for some domain.</summary>
    public bool IsListedAnywhere(string module) => ListedDomains.Any(d => IsListed(d, module));

    /// <summary>
    /// The domain's own client, or null. The platform hands over only pairs it allows; this refuses the newsroom's
    /// client again, so that a host that does not check cannot lend it to another domain.
    /// </summary>
    public ServiceClient? IdentityOf(string domain)
    {
        if (domain.Contains(':') || domain.Equals(WorkflowDomain.Newsroom, StringComparison.OrdinalIgnoreCase)) return null;
        if (Pair($"{Domains}:{domain}") is not { } client) return null;
        return client.Id.Equals(NewsroomClient, StringComparison.OrdinalIgnoreCase) ||
               client.Id.Equals(settings["Identity:ElsaClient:ClientId"], StringComparison.OrdinalIgnoreCase)
            ? null
            : client;
    }

    /// <summary>The client that reads the provider catalog, and nothing else.</summary>
    public ServiceClient? CatalogReader => Pair(CatalogReaderSection);

    private ServiceClient? Pair(string section) =>
        settings[$"{section}:ClientId"]?.Trim() is { Length: > 0 } id &&
        settings[$"{section}:ClientSecret"] is { } secret && !string.IsNullOrWhiteSpace(secret)
            ? new ServiceClient(id, secret)
            : null;
}
