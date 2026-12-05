using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>Someone without the right to manage grants tried to write a workflow that grants.</summary>
internal sealed class GrantRefusedException(string message) : InvalidOperationException(message);

/// <summary>
/// A "Grant permission" step hands out rights, so a workflow with one may be written or published only by a caller who
/// may design workflows and manage grants, both for the whole tenant. Without a request (an import at start-up) nobody
/// holds that, and such a workflow is refused. It cannot be a step of another workflow either, which someone without the
/// right could publish. Like <c>SharedWorkflowGuard</c> it sits on Elsa's definition store, which everything that writes
/// a definition goes through.
/// </summary>
internal static class GrantGuard
{
    /// <summary>The request's item that says its caller may write workflows that grant.</summary>
    public const string Item = "soft.square.net.elsa.may-grant";

    /// <summary>Notes on the request whether its caller may; the module's pipeline calls it before Elsa runs.</summary>
    public static async Task NoteAsync(HttpContext context, IAccessScopes access)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) return;
        context.Items[Item] =
            (await access.ScopesAsync(PlatformPermissions.GrantsManage, context.RequestAborted)).Contains(AccessScope.Tenant) &&
            (await access.ScopesAsync("workflow.design", context.RequestAborted)).Contains(AccessScope.Tenant);
    }

    public static void Protect(IServiceCollection services) =>
        SharedWorkflowGuard.Decorate<IWorkflowDefinitionStore>(services, (provider, inner) =>
            new GrantDefinitionStore(inner, provider.GetService<IHttpContextAccessor>()));

    /// <summary>In front of Elsa's endpoints: a refused write answers 403.</summary>
    public static async Task AnswerRefusalsAsync(HttpContext context, RequestDelegate next)
    {
        try { await next(context); }
        catch (GrantRefusedException refused) when (!context.Response.HasStarted)
        {
            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(
                new { status = 403, title = "Only someone who manages grants may do this.", detail = refused.Message },
                (JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
        }
    }

    internal static bool Grants(WorkflowDefinition definition) =>
        definition.StringData is { Length: > 0 } root &&
        (WorkflowDomains.TypesIn(root)?.Contains(RunGrantPermission.TypeName)
            ?? root.Contains(RunGrantPermission.TypeName, StringComparison.Ordinal));
}

internal sealed class GrantDefinitionStore(IWorkflowDefinitionStore inner, IHttpContextAccessor? http) : IWorkflowDefinitionStore
{
    private bool MayGrant => http?.HttpContext?.Items[GrantGuard.Item] is true;

    public async Task SaveAsync(WorkflowDefinition definition, CancellationToken cancellationToken = default)
    {
        await CheckAsync(definition, cancellationToken);
        await inner.SaveAsync(definition, cancellationToken);
    }

    public async Task SaveManyAsync(IEnumerable<WorkflowDefinition> definitions, CancellationToken cancellationToken = default)
    {
        var all = definitions.ToList();
        foreach (var definition in all) await CheckAsync(definition, cancellationToken);
        await inner.SaveManyAsync(all, cancellationToken);
    }

    public async Task<WorkflowDefinitionUpdateResult> TryUpdateLatestAsync(WorkflowDefinitionFilter filter,
        Func<WorkflowDefinition, bool> matchesExpected, Func<WorkflowDefinition, WorkflowDefinition> update,
        CancellationToken cancellationToken = default)
    {
        // What the update makes can only be seen inside it, where nothing can be looked up: look first.
        foreach (var stored in (await inner.FindManyAsync(filter, cancellationToken)).ToList())
        {
            var copy = stored.ShallowClone();
            copy.CustomProperties = new Dictionary<string, object>(stored.CustomProperties);
            await CheckAsync(update(copy), cancellationToken);
        }

        return await inner.TryUpdateLatestAsync(filter, matchesExpected, update, cancellationToken);
    }

    private async Task CheckAsync(WorkflowDefinition definition, CancellationToken ct)
    {
        if (!GrantGuard.Grants(definition)) return;
        if (definition.Options?.UsableAsActivity == true)
            throw new GrantRefusedException(
                $"'{definition.DefinitionId}' grants permissions: it cannot be a step of another workflow.");
        if (MayGrant) return;

        // Without the right, the stored row may only be marked as no longer the latest or no longer published (Elsa does
        // that when another version takes over, and a retraction takes rights away).
        var stored = await inner.FindAsync(new WorkflowDefinitionFilter { Id = definition.Id }, ct);
        if (stored is not null && stored.DefinitionId == definition.DefinitionId &&
            stored.StringData == definition.StringData && (stored.IsPublished || !definition.IsPublished))
            return;

        throw new GrantRefusedException(
            $"'{definition.DefinitionId}' has a 'Grant permission' step: writing or publishing it needs the right to design " +
            $"workflows and '{PlatformPermissions.GrantsManage}' for the whole tenant.");
    }

    public Task<long> DeleteAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(filter, cancellationToken);

    public Task<WorkflowDefinition?> FindAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default) =>
        inner.FindAsync(filter, cancellationToken);

    public Task<WorkflowDefinition?> FindAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindAsync(filter, order, cancellationToken);

    public Task<Page<WorkflowDefinition>> FindManyAsync(WorkflowDefinitionFilter filter, PageArgs pageArgs,
        CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, pageArgs, cancellationToken);

    public Task<Page<WorkflowDefinition>> FindManyAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, PageArgs pageArgs, CancellationToken cancellationToken = default) =>
        inner.FindManyAsync(filter, order, pageArgs, cancellationToken);

    public Task<IEnumerable<WorkflowDefinition>> FindManyAsync(WorkflowDefinitionFilter filter,
        CancellationToken cancellationToken = default) => inner.FindManyAsync(filter, cancellationToken);

    public Task<IEnumerable<WorkflowDefinition>> FindManyAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindManyAsync(filter, order, cancellationToken);

    public Task<Page<WorkflowDefinitionSummary>> FindSummariesAsync(WorkflowDefinitionFilter filter, PageArgs pageArgs,
        CancellationToken cancellationToken = default) => inner.FindSummariesAsync(filter, pageArgs, cancellationToken);

    public Task<Page<WorkflowDefinitionSummary>> FindSummariesAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, PageArgs pageArgs, CancellationToken cancellationToken = default) =>
        inner.FindSummariesAsync(filter, order, pageArgs, cancellationToken);

    public Task<IEnumerable<WorkflowDefinitionSummary>> FindSummariesAsync(WorkflowDefinitionFilter filter,
        CancellationToken cancellationToken = default) => inner.FindSummariesAsync(filter, cancellationToken);

    public Task<IEnumerable<WorkflowDefinitionSummary>> FindSummariesAsync<TOrderBy>(WorkflowDefinitionFilter filter,
        WorkflowDefinitionOrder<TOrderBy> order, CancellationToken cancellationToken = default) =>
        inner.FindSummariesAsync(filter, order, cancellationToken);

    public Task<WorkflowDefinition?> FindLastVersionAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken) =>
        inner.FindLastVersionAsync(filter, cancellationToken);

    public Task<bool> AnyAsync(WorkflowDefinitionFilter filter, CancellationToken cancellationToken = default) =>
        inner.AnyAsync(filter, cancellationToken);

    public Task<long> CountDistinctAsync(CancellationToken cancellationToken = default) =>
        inner.CountDistinctAsync(cancellationToken);

    public Task<bool> GetIsNameUnique(string name, string? definitionId = null, CancellationToken cancellationToken = default) =>
        inner.GetIsNameUnique(name, definitionId, cancellationToken);
}
