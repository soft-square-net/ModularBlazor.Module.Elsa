using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>
/// A token issued to the run viewer reads a run: it may call the routes below and no other, whatever its user may do
/// with another client. It never adds a right: the module's permission check still applies. Always in the pipeline;
/// other tokens pass through. The host accepts the viewer's audience on Elsa's API only, so the token is no use to any
/// other route either.
/// <para>
/// It does not limit the viewer to one run, and the browser's user can still sign in with another client. Which run a
/// person may see is a check of its own, not made here.
/// </para>
/// </summary>
internal sealed class ElsaViewerGate(RequestDelegate next)
{
    public const string ClientId = "elsa-viewer";
    /// <summary>The audience of the identity service's <c>elsa.view</c> scope.</summary>
    public const string Audience = "modular-elsa-viewer";
    private const string Api = "/elsa/api/";

    /// <summary>What Elsa Studio's instance viewer calls to draw a run. The two POSTs only read.</summary>
    internal static readonly FrozenSet<string> Routes = new[]
    {
        "GET descriptors/activities", "GET descriptors/activities/{typeName}", "GET descriptors/commit-strategies/activities",
        "GET descriptors/commit-strategies/workflows", "GET descriptors/expression-descriptors",
        "GET descriptors/incident-strategies", "GET descriptors/log-persistence-strategies",
        "GET descriptors/output-converters", "GET descriptors/storage-drivers", "GET descriptors/variables",
        "GET descriptors/workflow-activation-strategies", "GET features/installed", "GET package/version",
        "GET workflow-definitions/by-id/{id}",
        "GET workflow-instances/{id}", "GET workflow-instances/{id}/execution-state", "GET workflow-instances/{id}/journal",
        "POST workflow-instances/{id}/journal", "GET workflow-instances/{workflowInstanceId}/journal/{activityId}",
        "GET workflow-instances/{id}/variables", "GET activity-executions/list", "GET activity-executions/count",
        "GET activity-executions/by-id", "GET activity-executions/{id}", "GET activity-execution-summaries/list",
        "POST activity-executions/report"
    }.Select(r => r.Split(' ', 2)).Select(r => Key(r[0], Api + r[1])).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static string Key(string method, string pattern) => $"{method.ToUpperInvariant()} /{pattern.Trim('/')}";

    public async Task InvokeAsync(HttpContext context)
    {
        if (IsViewer(context) &&
            !(context.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: { } pattern } &&
              Routes.Contains(Key(context.Request.Method, pattern))))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { status = 403, title = "The run viewer only reads a run." },
                (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
            return;
        }

        await next(context);
    }

    private static bool IsViewer(HttpContext context) =>
        context.User.FindAll("client_id").Any(c => c.Value == ClientId) ||
        context.User.FindAll("aud").Any(c => c.Value == Audience);
}
