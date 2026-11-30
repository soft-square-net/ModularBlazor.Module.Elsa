using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Common.Models;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

/// <summary>One version of a workflow that ships as a JSON file.</summary>
/// <param name="Checksum">Of the file's JSON, so that spacing and line endings do not count.</param>
internal sealed record ShippedWorkflow(string DefinitionId, int Version, string Name, string Root, string Checksum, string File);

/// <summary>
/// The workflow files that ship with the module: those of the folder in <c>Elsa:ShippedWorkflows</c>, else those built
/// into the module from <c>Shipped/Workflows</c> (the host loads a module's assemblies from bytes, so a module cannot
/// find the folder it was installed in). A file is <c>{ "definitionId", "version", "name", "root" }</c>.
/// </summary>
internal sealed class ShippedWorkflowCatalog
{
    public const string FolderSetting = "Elsa:ShippedWorkflows";
    private const string ResourcePrefix = "ShippedWorkflows/";

    private readonly Lazy<IReadOnlyList<ShippedWorkflow>> _all;

    public ShippedWorkflowCatalog(IConfiguration settings) =>
        _all = new(() => Load(settings[FolderSetting]));

    public IReadOnlyList<ShippedWorkflow> All => _all.Value;

    public bool Ships(string definitionId) => All.Any(w => w.DefinitionId == definitionId);

    /// <summary>
    /// Whether every stored version is a shipped file as the importer wrote it. Stricter than <see cref="Ships"/>: a
    /// tenant's own definition that already had a shipped id is not one.
    /// </summary>
    public bool AreShipped(IReadOnlyList<WorkflowDefinition> versions) =>
        versions.Count > 0 && versions.All(v =>
            v.CustomProperties.TryGetValue(ShippedWorkflowImporter.ChecksumProperty, out var stored) &&
            All.Any(w => w.DefinitionId == v.DefinitionId && w.Version == v.Version && w.Checksum == stored?.ToString()));

    private static IReadOnlyList<ShippedWorkflow> Load(string? folder)
    {
        var files = string.IsNullOrWhiteSpace(folder)
            ? Embedded()
            : Directory.EnumerateFiles(folder, "*.json").Select(path => (Path.GetFileName(path), System.IO.File.ReadAllText(path)));

        var workflows = files.Select(file => Parse(file.Item1, file.Item2))
            .OrderBy(w => w.DefinitionId, StringComparer.Ordinal).ThenBy(w => w.Version).ToList();
        if (workflows.GroupBy(w => (w.DefinitionId, w.Version)).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw new InvalidOperationException(
                $"Two shipped files are version {twice.Key.Version} of workflow '{twice.Key.DefinitionId}'.");
        return workflows;
    }

    private static IEnumerable<(string, string)> Embedded()
    {
        var assembly = typeof(ShippedWorkflowCatalog).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            yield return (name[ResourcePrefix.Length..], reader.ReadToEnd());
        }
    }

    internal static ShippedWorkflow Parse(string file, string text)
    {
        if (JsonNode.Parse(text) is not JsonObject json ||
            json["definitionId"]?.GetValue<string>() is not { Length: > 0 } id ||
            json["version"]?.GetValue<int>() is not (> 0 and var version) ||
            json["root"] is not JsonObject root)
            throw new InvalidOperationException($"Shipped workflow file '{file}' needs definitionId, version and root.");

        var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToJsonString())));
        return new ShippedWorkflow(id, version, json["name"]?.GetValue<string>() ?? id, root.ToJsonString(), checksum, file);
    }
}

internal enum ShippedImportOutcome { Imported, Unchanged, Refused }

internal sealed record ShippedImport(string DefinitionId, int Version, ShippedImportOutcome Outcome, string? Reason = null);

/// <summary>
/// Puts the shipped workflow files into the current tenant. A (definition id, version) that the tenant has is never
/// written again: a file whose content changed under it is refused, as is a version somebody else made. A new version
/// is added beside the old ones, which instances keep running on.
/// </summary>
internal sealed class ShippedWorkflowImporter(
    ShippedWorkflowCatalog catalog, IWorkflowDefinitionStore store, IWorkflowDefinitionPublisher publisher,
    ITenantAccessor tenant, ILogger<ShippedWorkflowImporter> logger)
{
    public const string ChecksumProperty = "softsquare.shipped.sha256";

    public async Task<IReadOnlyList<ShippedImport>> ImportAsync(CancellationToken ct)
    {
        var results = new List<ShippedImport>();
        foreach (var shipped in catalog.All)
        {
            var result = await ImportAsync(shipped, ct);
            if (result.Outcome == ShippedImportOutcome.Refused)
                logger.LogError("Shipped workflow file {File} was not imported: {Reason}", shipped.File, result.Reason);
            results.Add(result);
        }

        return results;
    }

    private async Task<ShippedImport> ImportAsync(ShippedWorkflow shipped, CancellationToken ct)
    {
        var existing = await store.FindAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = shipped.DefinitionId, VersionOptions = VersionOptions.SpecificVersion(shipped.Version)
        }, ct);
        if (existing is not null)
            return existing.CustomProperties.TryGetValue(ChecksumProperty, out var stored) && stored?.ToString() == shipped.Checksum
                ? new(shipped.DefinitionId, shipped.Version, ShippedImportOutcome.Unchanged)
                : new(shipped.DefinitionId, shipped.Version, ShippedImportOutcome.Refused,
                    $"This tenant already has version {shipped.Version} of '{shipped.DefinitionId}' with other content. " +
                    "A released version never changes: ship the change as a new version.");

        // Versions go in upwards only: adding an older one later would make it the published one.
        var latest = await store.FindAsync(new WorkflowDefinitionFilter
        {
            DefinitionId = shipped.DefinitionId, VersionOptions = VersionOptions.Latest
        }, ct);
        if (latest is not null && latest.Version > shipped.Version)
            return new(shipped.DefinitionId, shipped.Version, ShippedImportOutcome.Refused,
                $"This tenant already has the later version {latest.Version} of '{shipped.DefinitionId}'.");

        var definition = new WorkflowDefinition
        {
            // The row's id has the tenant in it: one database may hold several tenants' workflows.
            Id = $"{shipped.DefinitionId}-v{shipped.Version}-{tenant.TenantId}",
            DefinitionId = shipped.DefinitionId,
            Version = shipped.Version,
            Name = shipped.Name,
            CreatedAt = DateTimeOffset.UtcNow,
            MaterializerName = JsonWorkflowMaterializer.MaterializerName,
            StringData = shipped.Root,
            IsReadonly = true,
            IsLatest = true,
            CustomProperties = new Dictionary<string, object> { [ChecksumProperty] = shipped.Checksum }
        };
        var published = await publisher.PublishAsync(definition, ct);
        return published.Succeeded
            ? new(shipped.DefinitionId, shipped.Version, ShippedImportOutcome.Imported)
            : new(shipped.DefinitionId, shipped.Version, ShippedImportOutcome.Refused,
                string.Join("; ", published.ValidationErrors.Select(e => e.Message)));
    }
}
