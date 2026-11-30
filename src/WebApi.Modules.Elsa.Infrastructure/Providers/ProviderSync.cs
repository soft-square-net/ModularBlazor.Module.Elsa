using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Tenancy;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// Brings one tenant up to date with the listed providers: notes their declarations, refreshes the activity registry,
/// and imports their default workflows.
/// <para>
/// A default workflow is the provider's file, read-only. Its id starts with the module's id, it passes the rules of its
/// domain and the checks of publishing, and a (definition id, version) the tenant has is never written again: changed
/// content under a released version is refused.
/// </para>
/// </summary>
internal sealed class ProviderSync(
    ProviderDirectory directory, IProviderBoard board, IActivityRegistry registry,
    IEnumerable<IActivityProvider> providers, ShippedWorkflowCatalog shipped, IWorkflowDefinitionStore store,
    IWorkflowDefinitionPublisher publisher, ITenantAccessor tenant, ProviderImport import,
    ProviderSyncState state, ILogger<ProviderSync> logger)
{
    public async Task<IReadOnlyList<ShippedImport>> SyncAsync(CancellationToken ct)
    {
        if (!directory.Settings.AnyListed) return [];
        await directory.RefreshAsync(ct);
        var listed = directory.Listed();

        var declarations = listed.SelectMany(p => Declared.Of(p.Domain, p.Provider))
            .Select(d => d.ToRow(tenant.TenantId!)).ToList();
        await board.InStoreAsync(tenant.TenantId!, async (declared, token) =>
        {
            await declared.SaveDeclarationsAsync(declarations, token);
            return true;
        }, ct);

        if (providers.OfType<ProviderActivityProvider>().FirstOrDefault() is { } activities)
            await registry.RefreshDescriptorsAsync(activities, ct);

        var results = new List<ShippedImport>();
        foreach (var (domain, provider) in listed)
        {
            // Only a domain that can be served gets workflows: publishing one checks that its steps could run.
            if (directory.Resolve(domain, provider.Module).Provider is null) continue;
            foreach (var file in provider.Definitions)
            {
                var result = await ImportAsync(domain, provider.Module, file, ct);
                if (result.Outcome == ShippedImportOutcome.Refused &&
                    state.IsNew($"{tenant.TenantId}|{provider.Module}|{file.Path}|{result.Reason}"))
                    logger.LogError("Default workflow {File} of module {Module} was not imported: {Reason}",
                        file.Path, provider.Module, result.Reason);
                results.Add(result);
            }
        }

        return results;
    }

    private async Task<ShippedImport> ImportAsync(string domain, string module, WorkflowDefinitionFile file,
        CancellationToken ct)
    {
        ShippedWorkflow workflow;
        try
        {
            workflow = ShippedWorkflowCatalog.Parse(file.Path, file.Definition.GetRawText());
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or JsonException)
        {
            return new(file.Path, 0, ShippedImportOutcome.Refused, exception.Message);
        }

        ShippedImport Refused(string reason) =>
            new(workflow.DefinitionId, workflow.Version, ShippedImportOutcome.Refused, reason);

        if (!RunRecordRef.IsSafeId(workflow.DefinitionId) ||
            !workflow.DefinitionId.StartsWith($"{module}-", StringComparison.Ordinal))
            return Refused($"A default workflow of module '{module}' has a definition id starting with '{module}-'.");
        if (shipped.Ships(workflow.DefinitionId))
            return Refused($"'{workflow.DefinitionId}' is a workflow that ships with the engine.");

        var versions = (await store.FindManyAsync(
            new WorkflowDefinitionFilter { DefinitionId = workflow.DefinitionId }, ct)).ToList();
        if (versions.Any(v => WorkflowDomains.ProviderOf(v) != module))
            return Refused($"This tenant has a workflow '{workflow.DefinitionId}' that is not the module's.");
        if (versions.FirstOrDefault(v => v.Version == workflow.Version) is { } existing)
            return existing.CustomProperties.TryGetValue(WorkflowDomains.ProviderChecksumProperty, out var stored) &&
                   stored?.ToString() == workflow.Checksum
                ? new(workflow.DefinitionId, workflow.Version, ShippedImportOutcome.Unchanged)
                : Refused($"This tenant already has version {workflow.Version} of '{workflow.DefinitionId}' with other " +
                          "content. A released version never changes: ship the change as a new version.");
        if (versions.Any(v => v.Version > workflow.Version))
            return Refused($"This tenant already has a later version of '{workflow.DefinitionId}'.");

        var definition = new WorkflowDefinition
        {
            Id = $"{workflow.DefinitionId}-v{workflow.Version}-{tenant.TenantId}",
            DefinitionId = workflow.DefinitionId,
            Version = workflow.Version,
            Name = workflow.Name,
            CreatedAt = DateTimeOffset.UtcNow,
            MaterializerName = JsonWorkflowMaterializer.MaterializerName,
            StringData = workflow.Root,
            IsReadonly = true,
            IsLatest = true,
            CustomProperties = new Dictionary<string, object>
            {
                [WorkflowDomains.Property] = domain,
                [WorkflowDomains.ProviderProperty] = module,
                [WorkflowDomains.ProviderChecksumProperty] = workflow.Checksum
            }
        };
        import.Provider = module;
        try
        {
            var published = await publisher.PublishAsync(definition, ct);
            return published.Succeeded
                ? new(workflow.DefinitionId, workflow.Version, ShippedImportOutcome.Imported)
                : Refused(string.Join("; ", published.ValidationErrors.Select(e => e.Message)));
        }
        catch (Exception exception) when (exception is WorkflowDomainException or SharedWorkflowException or JsonException)
        {
            return Refused(exception.Message);
        }
        finally { import.Provider = null; }
    }
}

/// <summary>What was already reported, so that a poll does not say it again.</summary>
internal sealed class ProviderSyncState
{
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public bool IsNew(string report)
    {
        lock (_reported) return _reported.Count < 1000 && _reported.Add(report);
    }
}

/// <summary>Runs <see cref="ProviderSync"/> for every active tenant at each poll, as one of the module's hosted services.</summary>
internal sealed class ProviderSyncService(
    IElsaRunner engine, ITenantDirectory tenants, IConfiguration settings, ILogger<ProviderSyncService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var provider = new ProviderSettings(settings);
        if (!provider.AnyListed) return;
        using var timer = new PeriodicTimer(provider.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                foreach (var tenant in tenants.All.Where(t => t.IsActive).ToArray())
                {
                    try
                    {
                        await SyncAsync(engine, tenant.Id, stoppingToken);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        logger.LogWarning(exception, "The provider sync for tenant {Tenant} failed.", tenant.Id);
                    }
                }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static Task<IReadOnlyList<ShippedImport>> SyncAsync(IElsaRunner engine, string tenantId, CancellationToken ct) =>
        engine.RunInTenantAsync(tenantId,
            (services, token) => ((ProviderSync)services.GetService(typeof(ProviderSync))!).SyncAsync(token), ct);
}

/// <summary>
/// Syncs a tenant when the host initializes it, after its tables and its engine, so that its activities are known before
/// its runs go on. A failure is left to the next poll.
/// </summary>
internal sealed class ProviderTenantInitializer(IElsaRunner engine, IConfiguration settings,
    ILogger<ProviderTenantInitializer> logger) : ITenantInitializer
{
    public async Task InitializeAsync(TenantInfo tenant, CancellationToken ct)
    {
        if (!new ProviderSettings(settings).AnyListed) return;
        if (engine is ElsaTenantEngines engines && engines.Problem(tenant) is not null) return;
        try
        {
            await ProviderSyncService.SyncAsync(engine, tenant.Id, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The provider sync for tenant {Tenant} failed; the next poll tries again.", tenant.Id);
        }
    }
}
