using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Contracts.Security;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure;

/// <summary>Checks Elsa API operations against host-owned tenant grants, independent of Elsa's built-in user store.</summary>
internal sealed class ElsaWorkflowPermissionMiddleware(RequestDelegate next, IConfiguration settings)
{
    private const string View = "workflow.view";
    private const string Design = "workflow.design";
    private const string Run = "workflow.run";

    public async Task InvokeAsync(HttpContext context, IAccessScopes access)
    {
        // Everything behind this runs with every Elsa permission, so an anonymous caller never gets past it.
        if (context.User.Identity?.IsAuthenticated != true)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var permission = RequiredPermission(context.Request.Method, context.Request.Path);
        var allowed = settings.GetValue(ElsaPressFilter.Setting, false)
            ? await FilteredAsync(context, access, permission)
            // Tenant-wide: without the press filter nothing behind this limits a call to a press or a category, so a
            // grant for one of those would otherwise reach every workflow and run of the tenant.
            : (await access.ScopesAsync(permission, context.RequestAborted)).Contains(AccessScope.Tenant);
        if (!allowed)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        // Whether this caller may write a workflow that grants permissions, for the check on the definition store.
        await GrantGuard.NoteAsync(context, access);
        await next(context);
    }

    /// <summary>
    /// With the press filter behind: the right for the whole tenant passes with the caller's grants as they are; a right
    /// for a press passes with every whole-tenant right taken away, so that the filter holds such a call to its presses.
    /// Reading runs takes <c>workflow.view</c> or <c>workflow.run</c>; the filter then checks each run, and for a post's
    /// run also whether the caller may see the post.
    /// </summary>
    private static async Task<bool> FilteredAsync(HttpContext context, IAccessScopes access, string permission)
    {
        var held = await PressAccess.OfAsync(access, context.RequestAborted);
        var whole = ReadsRuns(context.Request.Method, context.Request.Path)
            ? held.View.Tenant || held.Run.Tenant
            : permission switch { View => held.View.Tenant, Design => held.Design.Tenant, _ => held.Run.Tenant };
        if (!whole)
        {
            if (held.View.Presses.Count + held.Design.Presses.Count + held.Run.Presses.Count == 0) return false;
            held = new PressAccess(held.View with { Tenant = false }, held.Design with { Tenant = false },
                held.Run with { Tenant = false });
        }

        context.Items[PressAccess.Item] = held;
        // The filter runs on Elsa's own services: it gets the host's run check with the request. Without one, a press
        // opens no post's run.
        context.Items[typeof(IRunRecordAccess)] = context.RequestServices?.GetService(typeof(IRunRecordAccess));
        return true;
    }

    /// <summary>The calls that only read runs: the list of instances, one instance and its journal, and the two POSTs the
    /// run viewer reads with. Not an export, which hands out a run's whole state.</summary>
    internal static bool ReadsRuns(string method, PathString path)
    {
        var segments = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !Is(segments[0], "elsa") || !Is(segments[1], "api")) return false;
        var rest = segments[3..];
        if (rest.Any(s => Is(s, "export"))) return false;
        if (Is(segments[2], "workflow-instances"))
            return HttpMethods.IsGet(method) ||
                   (HttpMethods.IsPost(method) && (rest.Length == 0 || (rest.Length == 2 && Is(rest[1], "journal"))));
        if (Is(segments[2], "activity-executions"))
            return HttpMethods.IsGet(method) || (HttpMethods.IsPost(method) && rest is [var only] && Is(only, "report"));
        return Is(segments[2], "activity-execution-summaries") && HttpMethods.IsGet(method);
    }

    /// <summary>
    /// The platform permission of a request, by its path inside the module (<c>/elsa/api/...</c> and
    /// <c>/workflows/...</c>): <c>workflow.run</c> for instances and for whatever starts or resumes a workflow (whatever
    /// the method, since some of these also answer GET), else <c>workflow.view</c> to read and <c>workflow.design</c>
    /// to change.
    /// </summary>
    internal static string RequiredPermission(string method, PathString path)
    {
        var segments = (path.Value ?? string.Empty).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length > 0 && Is(segments[0], "workflows")) return Run;
        if (segments.Length > 2 && Is(segments[0], "elsa") && Is(segments[1], "api"))
        {
            var resource = segments[2];
            if (Is(resource, "workflow-instances") || Is(resource, "events") || Is(resource, "bookmarks") ||
                Is(resource, "resume") || Is(resource, "tasks"))
                return Run;
            if ((Is(resource, "workflow-definitions") || Is(resource, "bulk-actions")) &&
                segments.Skip(3).Any(s => Is(s, "execute") || Is(s, "dispatch") || Is(s, "bulk-dispatch")))
                return Run;
        }

        return HttpMethods.IsGet(method) || HttpMethods.IsHead(method) ? View : Design;
    }

    private static bool Is(string segment, string value) => segment.Equals(value, StringComparison.OrdinalIgnoreCase);
}
