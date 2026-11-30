using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>A listed, active provider with its domain's identity: the only kind anything is sent to.</summary>
internal sealed record UsableProvider(string Domain, WorkflowProvider Provider, ServiceClient Identity)
{
    public string Module => Provider.Module;
}

/// <summary>A provider that may be used, or why it may not.</summary>
internal sealed record ProviderResolution(UsableProvider? Provider, string? Problem);

/// <summary>
/// The provider catalog as last read, cut down to what the administrator listed. It is read with the catalog reader's
/// identity, with the revision as ETag; the platform pushes nothing, so it is polled. When it cannot be read, the last
/// copy stays. With no listing it is not read at all.
/// </summary>
internal sealed partial class ProviderDirectory(
    ProviderSettings settings, ProviderHttp http, TimeProvider clock, ILogger<ProviderDirectory> logger) : IDisposable
{
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private volatile WorkflowProviderCatalog? _catalog;
    private string? _tag;
    private DateTimeOffset _readAt;
    private string _reported = "";

    public ProviderSettings Settings => settings;

    /// <summary>The last copy of the catalog; null until it was read once.</summary>
    public WorkflowProviderCatalog? Catalog => _catalog;

    /// <summary>Reads the catalog again when the copy is older than the poll interval.</summary>
    public Task RefreshAsync(CancellationToken ct) => RefreshAsync(settings.PollInterval, ct);

    /// <param name="olderThan">Reads only when the last try is at least this old; zero reads now.</param>
    public async Task RefreshAsync(TimeSpan olderThan, CancellationToken ct)
    {
        if (!settings.AnyListed) return;
        await _refresh.WaitAsync(ct);
        try
        {
            if (olderThan > TimeSpan.Zero && clock.GetUtcNow() - _readAt < olderThan) return;
            _readAt = clock.GetUtcNow();
            if (settings.CatalogReader is { } reader) await ReadAsync(reader, ct);
            Report();
        }
        finally { _refresh.Release(); }
    }

    private async Task ReadAsync(ServiceClient reader, CancellationToken ct)
    {
        try
        {
            var answer = await http.SendAsync(reader, null, HttpMethod.Get, WorkflowProviderCatalog.Route, null,
                _catalog is null ? null : _tag, ct);
            if (answer.Status == HttpStatusCode.NotModified && _catalog is not null) return;
            if (!answer.IsSuccess)
            {
                logger.LogWarning("The workflow provider catalog answered {Status}; the last copy stays.", (int)answer.Status);
                return;
            }

            if (JsonSerializer.Deserialize<WorkflowProviderCatalog>(answer.Body, PlatformApi.Json) is not { Providers: not null } read)
            {
                logger.LogWarning("The workflow provider catalog could not be read; the last copy stays.");
                return;
            }

            _catalog = read;
            _tag = answer.ETag;
        }
        catch (Exception exception) when (exception is PlatformUnavailableException or JsonException)
        {
            logger.LogWarning(exception, "The workflow provider catalog could not be read; the last copy stays.");
        }
    }

    /// <summary>What keeps a listing from working, said once for each change.</summary>
    private void Report()
    {
        var problems = Problems();
        var all = string.Join(" ", problems);
        if (all == _reported) return;
        _reported = all;
        foreach (var problem in problems) logger.LogError("Workflow providers: {Problem}", problem);
    }

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!settings.AnyListed) return problems;
        if (settings.CatalogReader is null)
            problems.Add("Modules are listed, but the host gives no catalog reader (Workflows:CatalogReader); " +
                         "no provider can be read.");
        foreach (var domain in settings.ListedDomains)
        {
            if (settings.IdentityOf(domain) is null)
                problems.Add($"Domain listed but no identity: '{domain}' has no usable client in " +
                             $"Workflows:Domains:{domain}; nothing is sent for it.");
            if (_catalog is null) continue;
            foreach (var module in settings.ListedFor(domain).Order(StringComparer.Ordinal))
                if (Find(domain, module) is null)
                    problems.Add($"Module '{module}', listed for domain '{domain}', is not an active provider of it.");
        }

        return problems;
    }

    private WorkflowProvider? Find(string domain, string module) =>
        ModuleId().IsMatch(module)
            ? _catalog?.Providers.FirstOrDefault(p =>
                string.Equals(p.Module, module, StringComparison.Ordinal) &&
                string.Equals(p.Workflows?.Domain?.Key, domain, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>
    /// The provider, when it may be used for the domain now: listed, with an identity, and active in the catalog. The
    /// listing and the identity are looked at first, so that nothing is read from, or about, anything else.
    /// </summary>
    public ProviderResolution Resolve(string domain, string module)
    {
        if (!settings.IsListed(domain, module))
            return new(null, $"No administrator listed module '{module}' for domain '{domain}'.");
        if (settings.IdentityOf(domain) is not { } identity)
            return new(null, $"Domain listed but no identity: '{domain}'.");
        if (_catalog is null) return new(null, "The workflow provider catalog has not been read.");
        return Find(domain, module) is { } provider
            ? new(new UsableProvider(domain, provider, identity), null)
            : new(null, $"Module '{module}' is not an active workflow provider of domain '{domain}'.");
    }

    /// <summary>
    /// The listed, active providers, whether or not their domain has an identity: what the designer offers and whose
    /// default workflows are taken. Nothing of an unlisted module is here.
    /// </summary>
    public IReadOnlyList<(string Domain, WorkflowProvider Provider)> Listed() =>
        settings.ListedDomains.SelectMany(domain => settings.ListedFor(domain).Order(StringComparer.Ordinal)
                .Select(module => (Domain: domain, Provider: Find(domain, module))))
            .Where(p => p.Provider is not null)
            .Select(p => (p.Domain, p.Provider!))
            .ToList();

    /// <summary>
    /// The address of a declared route. The platform checked the path at upload; it is checked again here, because it
    /// becomes the address the domain's token is sent to.
    /// </summary>
    public static string? Route(string module, string path, string recordId)
    {
        if (!ModuleId().IsMatch(module) || string.IsNullOrEmpty(path)) return null;
        var segments = path.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i] == WorkflowActionDefinition.IdPlaceholder) segments[i] = Uri.EscapeDataString(recordId);
            else if (!PathSegment().IsMatch(segments[i]) || segments[i] is "." or "..") return null;
        }

        // A record id of dots would climb out of the module's routes.
        return recordId is "." or ".." ? null : $"/api/{module}/{string.Join('/', segments)}";
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex ModuleId();

    [GeneratedRegex("^[A-Za-z0-9._~-]+$")]
    private static partial Regex PathSegment();

    public void Dispose() => _refresh.Dispose();
}
