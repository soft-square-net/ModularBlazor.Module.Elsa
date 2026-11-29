namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

/// <summary>What a route touches, which decides how the filter checks a call of it.</summary>
internal enum Touches
{
    /// <summary>Nothing of any press: what the designer offers (activity types, strategies, features).</summary>
    Catalog,
    DefinitionList,
    InstanceList,
    /// <summary>The definition the route's {definitionId} names.</summary>
    Definition,
    /// <summary>The definition owning the version row the route's {id} names.</summary>
    DefinitionVersion,
    /// <summary>The instance the route's {id} or {workflowInstanceId} names.</summary>
    Instance,
    /// <summary>The instance the query's WorkflowInstanceId names.</summary>
    InstanceInQuery,
    /// <summary>The instance of the activity execution the query's or route's id names.</summary>
    ActivityExecution,
    /// <summary>The instance the body's workflowInstanceId names.</summary>
    InstanceInBody,
    /// <summary>A definition sent in the body: save, or import.</summary>
    DefinitionInBody,
    /// <summary>The definitions the body's definitionIds name.</summary>
    DefinitionsInBody,
    /// <summary>The version rows the body's ids name.</summary>
    VersionsInBody,
    /// <summary>Anything in the tenant: for tenant-wide holders only.</summary>
    Tenant
}

internal enum Does { Read, Change, Run }

/// <param name="Content">The route puts a stored version into effect, so its activities are checked again.</param>
internal sealed record PressRoute(Touches Touches, Does Does, bool Content = false);

/// <summary>
/// Every route of Elsa's API that may be called while the press filter is on, by method and Elsa's own route pattern.
/// A route that is not here is refused for everyone, a tenant admin included: also whatever a later Elsa adds.
/// Left out on purpose: the runtime's pause and drain, running a single activity (tests/activities), file import
/// (a zip the filter cannot check), instance import, dead letters, retries, update-references, definition reload.
/// </summary>
internal static class ElsaPressRoutes
{
    private const string Api = "/elsa/api/";

    public static readonly IReadOnlyDictionary<string, PressRoute> All = Build();

    public static string Key(string method, string pattern) => $"{method.ToUpperInvariant()} /{pattern.Trim('/')}";

    private static Dictionary<string, PressRoute> Build()
    {
        var routes = new Dictionary<string, PressRoute>(StringComparer.OrdinalIgnoreCase);
        void Add(string methods, string pattern, Touches touches, Does does, bool content = false)
        {
            foreach (var method in methods.Split(' '))
                routes.Add(Key(method, Api + pattern), new PressRoute(touches, does, content));
        }

        foreach (var catalog in new[]
        {
            "descriptors/activities", "descriptors/activities/{typeName}", "descriptors/commit-strategies/activities",
            "descriptors/commit-strategies/workflows", "descriptors/expression-descriptors",
            "descriptors/incident-strategies", "descriptors/log-persistence-strategies", "descriptors/output-converters",
            "descriptors/storage-drivers", "descriptors/variables", "descriptors/workflow-activation-strategies",
            "features/installed", "features/installed/{fullName}", "package/version",
            // Says whether a name is taken in the tenant, nothing else; the designer's "new workflow" asks it.
            "workflow-definitions/validation/is-name-unique"
        })
            Add("GET", catalog, Touches.Catalog, Does.Read);

        // Definitions
        Add("GET", "workflow-definitions", Touches.DefinitionList, Does.Read);
        Add("GET", "workflow-definitions/by-definition-id/{definitionId}", Touches.Definition, Does.Read);
        Add("GET", "workflow-definitions/by-id/{id}", Touches.DefinitionVersion, Does.Read);
        Add("GET", "workflow-definitions/{definitionId}", Touches.Definition, Does.Read);
        Add("GET", "workflow-definitions/{definitionId}/versions", Touches.Definition, Does.Read);
        Add("GET POST", "workflow-definitions/{definitionId}/export", Touches.Definition, Does.Read);
        Add("POST", "workflow-definitions", Touches.DefinitionInBody, Does.Change);
        Add("POST PUT", "workflow-definitions/{definitionId}/import", Touches.DefinitionInBody, Does.Change);
        Add("POST PUT", "workflow-definitions/import", Touches.DefinitionInBody, Does.Change);
        Add("POST", "workflow-definitions/{definitionId}/publish", Touches.Definition, Does.Change, content: true);
        Add("POST", "workflow-definitions/{definitionId}/retract", Touches.Definition, Does.Change);
        Add("POST", "workflow-definitions/{definitionId}/revert/{version}", Touches.Definition, Does.Change, content: true);
        Add("DELETE", "workflow-definitions/{definitionId}", Touches.Definition, Does.Change);
        Add("DELETE", "workflow-definitions/{definitionId}/version/{version}", Touches.Definition, Does.Change);
        Add("DELETE", "workflow-definition-versions/{id}", Touches.DefinitionVersion, Does.Change);
        Add("POST GET", "workflow-definitions/{definitionId}/execute", Touches.Definition, Does.Run, content: true);
        Add("POST", "workflow-definitions/{definitionId}/dispatch", Touches.Definition, Does.Run, content: true);
        Add("POST", "workflow-definitions/{definitionId}/bulk-dispatch", Touches.Definition, Does.Run, content: true);
        Add("POST", "bulk-actions/publish/workflow-definitions/by-definition-ids", Touches.DefinitionsInBody, Does.Change, content: true);
        Add("POST", "bulk-actions/retract/workflow-definitions/by-definition-ids", Touches.DefinitionsInBody, Does.Change);
        Add("POST", "bulk-actions/delete/workflow-definitions/by-definition-id", Touches.DefinitionsInBody, Does.Change);
        Add("POST", "bulk-actions/delete/workflow-definitions/by-id", Touches.VersionsInBody, Does.Change);
        Add("GET POST", "bulk-actions/export/workflow-definitions", Touches.Tenant, Does.Read);
        Add("GET", "workflow-definitions/many-by-id", Touches.Tenant, Does.Read);
        Add("GET", "workflow-definitions/query/count", Touches.Tenant, Does.Read);
        Add("GET", "workflow-definitions/subgraph/{id}", Touches.Tenant, Does.Read);
        Add("GET", "workflow-definitions/subgraph/segments/{id}", Touches.Tenant, Does.Read);
        Add("GET", "workflow-definitions/{definitionId}/consumers", Touches.Tenant, Does.Read);

        // Instances, their journal and logs
        Add("GET POST", "workflow-instances", Touches.InstanceList, Does.Read);
        Add("GET", "workflow-instances/{id}", Touches.Instance, Does.Read);
        Add("GET", "workflow-instances/{id}/execution-state", Touches.Instance, Does.Read);
        Add("GET POST", "workflow-instances/{id}/journal", Touches.Instance, Does.Read);
        Add("GET", "workflow-instances/{workflowInstanceId}/journal/{activityId}", Touches.Instance, Does.Read);
        Add("GET", "workflow-instances/{id}/variables", Touches.Instance, Does.Read);
        Add("GET", "activity-executions/list", Touches.InstanceInQuery, Does.Read);
        Add("GET", "activity-executions/count", Touches.InstanceInQuery, Does.Read);
        Add("GET", "activity-execution-summaries/list", Touches.InstanceInQuery, Does.Read);
        Add("GET", "activity-executions/by-id", Touches.ActivityExecution, Does.Read);
        Add("GET", "activity-executions/{id}", Touches.ActivityExecution, Does.Read);
        Add("POST", "activity-executions/report", Touches.InstanceInBody, Does.Read);
        Add("GET", "activity-executions/{id}/call-stack", Touches.Tenant, Does.Read);
        Add("GET POST", "workflow-instances/{id}/export", Touches.Tenant, Does.Read);
        Add("POST", "workflow-instances/{id}/variables", Touches.Tenant, Does.Change);
        Add("DELETE", "workflow-instances/{id}", Touches.Tenant, Does.Run);
        Add("POST", "cancel/workflow-instances/{id}", Touches.Tenant, Does.Run);
        Add("POST", "bulk-actions/cancel/workflow-instances", Touches.Tenant, Does.Run);
        Add("POST", "bulk-actions/delete/workflow-instances", Touches.Tenant, Does.Run);
        Add("POST", "bulk-actions/delete/workflow-instances/by-id", Touches.Tenant, Does.Run);

        // Signals wake every waiting instance of that name in the tenant, whatever its press.
        Add("POST", "events/{eventName}/trigger", Touches.Tenant, Does.Run);
        Add("GET", "events/trigger", Touches.Tenant, Does.Run);
        Add("GET POST", "bookmarks/resume", Touches.Tenant, Does.Run);
        Add("POST", "tasks/{taskId}/complete", Touches.Tenant, Does.Run);

        // The module's own dry run reads a post with the workflows' rights.
        routes.Add(Key("POST", "newsroom/dry-run"), new PressRoute(Touches.Tenant, Does.Change));
        routes.Add(Key("POST", "newsroom/test-start"), new PressRoute(Touches.Tenant, Does.Change));
        return routes;
    }
}
