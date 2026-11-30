using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Common.Multitenancy;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using soft.square.net.WebApi.Contracts.Runs;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

/// <summary>
/// In front of Elsa's whole API, after routing and before the endpoint: it sees the route Elsa will run, not just a path.
/// Refuses by default: a route that is not in <see cref="ElsaPressRoutes"/>, and a request without the caller's press
/// scopes. What a caller may not read answers 404; what they may read but not change answers 403. A caller held to a
/// press reads a post's run only when they may also see the post, and finds no post's run in a list.
/// </summary>
internal sealed class ElsaPressFilter(RequestDelegate next)
{
    public const string Setting = "Elsa:PressFilter";
    private const string DefinitionId = "definitionId";

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items[PressAccess.Item] is not PressAccess access ||
            context.GetEndpoint() is not RouteEndpoint endpoint || endpoint.RoutePattern.RawText is not { } pattern ||
            !ElsaPressRoutes.All.TryGetValue(ElsaPressRoutes.Key(context.Request.Method, pattern), out var route))
        {
            await RefuseAsync(context, 403, "This workflow operation is not available.");
            return;
        }

        var call = new Call(context, access, route,
            context.RequestServices.GetRequiredService<ElsaPressDefinitions>(),
            context.RequestServices.GetRequiredService<ShippedWorkflowCatalog>());
        try
        {
            await call.ReadBodyAsync();
            call.RefuseOverrides(endpoint);
            await call.CheckAsync();
        }
        catch (Refused refused)
        {
            await RefuseAsync(context, refused.Status, refused.Message);
            return;
        }

        if (route.Touches is Touches.DefinitionList or Touches.InstanceList && !call.Scope.Tenant)
            await call.ListAsync(next);
        else if (!WholeTenant(access) && pattern.EndsWith("descriptors/activities", StringComparison.OrdinalIgnoreCase))
            await WithoutProviderStepsAsync(context, next);
        else
            await next(context);
    }

    private static bool WholeTenant(PressAccess access) => access.View.Tenant || access.Design.Tenant || access.Run.Tenant;

    /// <summary>
    /// Other business domains' steps are for the tenant's own workflow people: a press's user is not told of them.
    /// </summary>
    private static async Task WithoutProviderStepsAsync(HttpContext context, RequestDelegate endpoint)
    {
        var original = context.Response.Body;
        using var captured = new MemoryStream();
        context.Response.Body = captured;
        try { await endpoint(context); }
        finally { context.Response.Body = original; }

        if (context.Response.StatusCode != StatusCodes.Status200OK)
        {
            captured.Position = 0;
            await captured.CopyToAsync(original, context.RequestAborted);
            return;
        }

        if (JsonNode.Parse(captured.ToArray()) is not JsonObject answer ||
            answer.FirstOrDefault(p => p.Key.Equals("items", StringComparison.OrdinalIgnoreCase)).Value is not JsonArray items)
        {
            context.Response.ContentLength = null;
            await RefuseAsync(context, 403, "The list could not be checked.");
            return;
        }

        foreach (var item in items.ToList())
            if (item is not JsonObject entry ||
                entry.FirstOrDefault(p => p.Key.Equals("typeName", StringComparison.OrdinalIgnoreCase)).Value?.ToString()
                    is not { } type ||
                type.StartsWith(ProviderTypes.Prefix, StringComparison.OrdinalIgnoreCase))
                items.Remove(item);
        if (answer.ContainsKey("count")) answer["count"] = items.Count;

        var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
        context.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes, context.RequestAborted);
    }

    private static Task RefuseAsync(HttpContext context, int status, string detail)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { status, title = "Refused by the press filter.", detail },
            (JsonSerializerOptions?)null, "application/problem+json", context.RequestAborted);
    }

    private sealed class Refused(int status, string message) : Exception(message)
    {
        public int Status => status;
    }

    private sealed class Call(HttpContext context, PressAccess access, PressRoute route,
        ElsaPressDefinitions definitions, ShippedWorkflowCatalog shipped)
    {
        private JsonObject? _body;
        private readonly Dictionary<string, (string? Label, bool Shipped)> _labels = new(StringComparer.Ordinal);
        private CancellationToken Ct => context.RequestAborted;

        /// <summary>Whoever may view or run a press's workflows may read its runs.</summary>
        private PressScope Runs => new(access.View.Tenant || access.Run.Tenant,
            access.View.Presses.Concat(access.Run.Presses).ToHashSet(StringComparer.Ordinal));

        private bool ReadsRuns => route.Does == Does.Read && route.Touches is Touches.InstanceList or Touches.Instance
            or Touches.InstanceInQuery or Touches.ActivityExecution or Touches.InstanceInBody;

        public PressScope Scope => ReadsRuns ? Runs : route.Does switch
        {
            Does.Read => access.View, Does.Change => access.Design, _ => access.Run
        };

        private static Refused Hidden() => new(404, "No such workflow.");
        private static Refused Forbidden(string why = "Your press may not do this.") => new(403, why);
        private static Refused Bad(string why) => new(400, why);

        // ---- the body, read once and passed on as read, so that Elsa cannot read something else from it

        public async Task ReadBodyAsync()
        {
            var request = context.Request;
            // Elsa binds a body on any method. These need none, so Elsa gets none.
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsDelete(request.Method))
            {
                Replace([]);
                request.ContentType = null;
                return;
            }

            using var buffer = new MemoryStream();
            await request.Body.CopyToAsync(buffer, Ct);
            if (buffer.Length == 0)
            {
                Replace([]);
                return;
            }

            if (!request.HasJsonContentType()) throw Bad("Send JSON.");
            try
            {
                using var document = JsonDocument.Parse(buffer.ToArray());
                RefuseRepeatedNames(document.RootElement);
                _body = JsonNode.Parse(buffer.ToArray()) as JsonObject ?? throw Bad("Send a JSON object.");
            }
            catch (JsonException) { throw Bad("Send valid JSON."); }
            Replace(buffer.ToArray());
        }

        /// <summary>Elsa matches names without regard to case, so "id" and "Id" could each be read by one side.</summary>
        private static void RefuseRepeatedNames(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) RefuseRepeatedNames(item);
            if (element.ValueKind != JsonValueKind.Object) return;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!seen.Add(property.Name)) throw Bad($"'{property.Name}' is given more than once.");
                RefuseRepeatedNames(property.Value);
            }
        }

        private void Replace(byte[] bytes)
        {
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
        }

        private void WriteBody() => Replace(Encoding.UTF8.GetBytes(_body!.ToJsonString()));

        /// <summary>Elsa lets the query, and the body, overwrite what the path named. What was checked must be what runs.</summary>
        public void RefuseOverrides(RouteEndpoint endpoint)
        {
            foreach (var name in endpoint.RoutePattern.Parameters.Select(p => p.Name))
            {
                if (context.Request.Query.ContainsKey(name)) throw Bad($"'{name}' belongs in the path only.");
                if (_body is not null && Find(_body, name) is { } stated &&
                    stated.Value?.ToString() != context.Request.RouteValues[name]?.ToString())
                    throw Bad($"'{name}' in the body differs from the path.");
            }
        }

        private static KeyValuePair<string, JsonNode?>? Find(JsonObject node, string name)
        {
            foreach (var pair in node)
                if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair;
            return null;
        }

        private static string? Text(JsonObject node, string name) =>
            Find(node, name)?.Value is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

        private static void Remove(JsonObject node, string name)
        {
            if (Find(node, name) is { } pair) node.Remove(pair.Key);
        }

        private string RouteValue(string name) =>
            context.Request.RouteValues[name]?.ToString() is { Length: > 0 } value ? value : throw Hidden();

        private string QueryValue(string name) =>
            context.Request.Query[name] is { Count: 1 } values && values[0] is { Length: > 0 } value && !value.Contains(',')
                ? value
                : throw Bad($"Name one {name}.");

        // ---- who may

        public async Task CheckAsync()
        {
            var scope = Scope;
            if (!scope.Tenant && scope.Presses.Count == 0) throw Forbidden();
            // Elsa lets the query overwrite the body: where the body is what gets checked, there is no query.
            if (route.Touches is Touches.DefinitionInBody or Touches.DefinitionsInBody or Touches.VersionsInBody
                    or Touches.InstanceInBody && context.Request.Query.Count > 0)
                throw Bad("This call takes no query.");

            switch (route.Touches)
            {
                case Touches.Catalog:
                    if (!WholeTenant(access) && context.Request.RouteValues["typeName"]?.ToString() is { } named &&
                        named.StartsWith(ProviderTypes.Prefix, StringComparison.OrdinalIgnoreCase))
                        throw Hidden();
                    return;
                case Touches.DefinitionList:
                case Touches.InstanceList:
                    return;
                case Touches.Tenant:
                    if (!scope.Tenant) throw Forbidden("This needs the right for the whole tenant.");
                    return;
                case Touches.Definition:
                    var definitionId = RouteValue(DefinitionId);
                    await AllowAsync(definitionId, scope);
                    if (route.Content) await CheckStoredAsync(definitionId, scope);
                    if (route.Does == Does.Run && !scope.Tenant) NarrowRun();
                    return;
                case Touches.DefinitionVersion:
                    var row = await definitions.VersionRowAsync(RouteValue("id"), Ct) ?? throw Hidden();
                    await AllowAsync(row.DefinitionId, scope);
                    return;
                case Touches.Instance:
                    await AllowInstanceAsync(context.Request.RouteValues.ContainsKey("workflowInstanceId")
                        ? RouteValue("workflowInstanceId")
                        : RouteValue("id"), scope);
                    return;
                case Touches.InstanceInQuery:
                    await AllowInstanceAsync(QueryValue("WorkflowInstanceId"), scope);
                    return;
                case Touches.ActivityExecution:
                    var id = context.Request.RouteValues.ContainsKey("id") ? RouteValue("id") : QueryValue("id");
                    var record = await context.RequestServices.GetRequiredService<IActivityExecutionStore>()
                        .FindAsync(new ActivityExecutionRecordFilter { Id = id }, Ct) ?? throw Hidden();
                    await AllowInstanceAsync(record.WorkflowInstanceId, scope);
                    return;
                case Touches.InstanceInBody:
                    await AllowInstanceAsync((_body is null ? null : Text(_body, "workflowInstanceId")) ?? throw Bad("Name one workflowInstanceId."), scope);
                    return;
                case Touches.DefinitionInBody:
                    await CheckSentAsync(scope);
                    return;
                case Touches.DefinitionsInBody:
                    foreach (var each in Ids("definitionIds"))
                    {
                        await AllowAsync(each, scope);
                        if (route.Content) await CheckStoredAsync(each, scope);
                    }
                    return;
                case Touches.VersionsInBody:
                    foreach (var each in Ids("ids"))
                        await AllowAsync((await definitions.VersionRowAsync(each, Ct) ?? throw Hidden()).DefinitionId, scope);
                    return;
                default:
                    throw Forbidden();
            }
        }

        private List<string> Ids(string name)
        {
            if (_body is null || Find(_body, name)?.Value is not JsonArray array || array.Count == 0)
                throw Bad($"Name the {name}.");
            return array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw Bad($"Name the {name}.")).ToList();
        }

        private async Task<(string? Label, bool Shipped)> DefinitionAsync(string definitionId)
        {
            if (!_labels.TryGetValue(definitionId, out var found))
            {
                var versions = await definitions.VersionsAsync(definitionId, Ct);
                _labels[definitionId] = found = (ElsaPressDefinitions.LabelOf(versions), shipped.AreShipped(versions));
            }
            return found;
        }

        private async Task<string?> LabelAsync(string definitionId) => (await DefinitionAsync(definitionId)).Label;

        private bool Sees(string? label, bool shippedDefault) =>
            label is null ? access.View.Tenant : access.View.CanRead(label, shippedDefault);

        private async Task AllowAsync(string definitionId, PressScope scope)
        {
            // A shipped default is changed by a new file in the module, never through the API.
            if (route.Does == Does.Change && shipped.Ships(definitionId))
                throw Forbidden("A shipped workflow is read-only; copy it under a new name.");

            var (label, isShipped) = await DefinitionAsync(definitionId);
            var allowed = label is null ? scope.Tenant
                : route.Does == Does.Read ? scope.CanRead(label, isShipped) : scope.CanChange(label);
            if (!allowed) throw Sees(label, isShipped) ? Forbidden() : Hidden();
        }

        private async Task AllowInstanceAsync(string instanceId, PressScope scope)
        {
            var instance = await context.RequestServices.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = instanceId }, Ct) ?? throw Hidden();
            if (scope.Tenant) return;
            var binding = await context.RequestServices.GetRequiredService<IRunBindings>()
                .FindAsync(TenantId, instance.Id, Ct);
            // A run bound to a post is its post's press's, whatever workflow it runs; any other has its workflow's press.
            var label = binding?.PressId ?? await LabelAsync(instance.DefinitionId);
            // A system workflow's run without a post may be any press's work, so a press's right does not reach it.
            if (label is null || label == PressLabel.System || !scope.Presses.Contains(label)) throw Hidden();
            if (binding is not null && !await SeesPostAsync(binding)) throw Hidden();
        }

        /// <summary>
        /// A press's right alone opens no post's run: the caller must also see the post. Content says so, asked as the
        /// caller about the post's main run, which a content's run belongs to. Anything but its yes is a no. It only
        /// narrows: it never opens a run the caller's workflow rights do not.
        /// </summary>
        private Task<bool> SeesPostAsync(RunBindingRow binding) =>
            context.Items[typeof(IRunRecordAccess)] is IRunRecordAccess records
                ? records.MayViewRunAsync(
                    new RunRecordRef("content", "post", binding.PostId.ToString(CultureInfo.InvariantCulture)),
                    binding.RootInstanceId, Ct)
                : Task.FromResult(false);

        private string TenantId => context.RequestServices.GetRequiredService<ITenantAccessor>().TenantId!;

        /// <summary>Which of these runs are bound to a post.</summary>
        private async Task<HashSet<string>> BoundAsync(IReadOnlyCollection<string> instanceIds) =>
            (await context.RequestServices.GetRequiredService<IRunBindings>().InStoreAsync(TenantId,
                (store, token) => store.PressesAsync(instanceIds, token), Ct)).Keys.ToHashSet(StringComparer.Ordinal);

        private async Task CheckStoredAsync(string definitionId, PressScope scope)
        {
            var versions = await definitions.VersionsAsync(definitionId, Ct);
            // The version the call puts into effect; code workflows have no stored activities.
            var wanted = int.TryParse(context.Request.RouteValues["version"]?.ToString(), out var number)
                ? versions.Where(v => v.Version == number)
                : versions.Where(v => v.IsLatest || v.IsPublished);
            var press = await LabelAsync(definitionId) != PressLabel.System; // a press's workflow keeps to its list
            foreach (var version in wanted)
                if (await definitions.RefusedAsync(version.StringData, press || !scope.Tenant, Ct) is { } why)
                    throw Forbidden(why);
        }

        /// <summary>A press's run takes its input and version choice only: an instance id could name another run.</summary>
        private void NarrowRun()
        {
            if (HttpMethods.IsGet(context.Request.Method)) throw Forbidden("Start the workflow with POST.");
            if (context.Request.Query.Keys.Any(k => !k.Equals("versionOptions", StringComparison.OrdinalIgnoreCase)))
                throw Bad("This call takes only versionOptions in its query.");
            if (_body is null) return;
            foreach (var name in _body.Select(p => p.Key).ToList())
                if (!name.Equals("input", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("versionOptions", StringComparison.OrdinalIgnoreCase))
                    _body.Remove(name);
            WriteBody();
        }

        // ---- a definition sent in the body

        private async Task CheckSentAsync(PressScope scope)
        {
            if (_body is null) throw Bad("Send the workflow.");
            var wrapped = !context.Request.Path.Value!.EndsWith("/import", StringComparison.OrdinalIgnoreCase);
            var model = !wrapped ? _body : Find(_body, "model")?.Value as JsonObject ?? throw Bad("Send the workflow.");

            var routeId = context.Request.RouteValues[DefinitionId]?.ToString();
            var id = Text(model, DefinitionId);
            if (routeId is not null && id is not null && id != routeId)
                throw Bad("The workflow's definitionId differs from the path.");
            id ??= routeId;
            if (routeId is not null) model[Find(model, DefinitionId)?.Key ?? DefinitionId] = routeId;

            // A version row's id could name another definition's row, which saving would overwrite.
            if (Text(model, "id") is { } rowId && await definitions.VersionRowAsync(rowId, Ct) is { } row && row.DefinitionId != id)
                throw Forbidden("That version belongs to another workflow.");

            var versions = id is null ? [] : await definitions.VersionsAsync(id, Ct);
            if (id is not null && shipped.Ships(id))
                throw Forbidden("A shipped workflow is read-only; copy it under a new name.");

            var properties = Find(model, "customProperties")?.Value as JsonObject;
            var stated = properties is null ? null : Find(properties, PressLabel.Property)?.Value?.ToString();
            if (stated is { Length: 0 }) stated = null;

            string label;
            if (versions.Count > 0)
            {
                label = ElsaPressDefinitions.LabelOf(versions) ?? throw Forbidden("The workflow's versions disagree about its press.");
                if (!scope.CanChange(label)) throw Sees(label, shipped.AreShipped(versions)) ? Forbidden() : Hidden();
                if (stated is not null && stated != label) throw Forbidden("A workflow's press cannot be changed.");
            }
            else
            {
                // Runs are labelled by their definition: a new one must not take over what an earlier one left behind.
                if (id is not null && await context.RequestServices.GetRequiredService<IWorkflowInstanceStore>()
                        .CountAsync(new WorkflowInstanceFilter { DefinitionId = id }, Ct) > 0)
                    throw Forbidden("Runs of an earlier workflow have this id; use another.");
                label = stated
                        ?? (scope.Tenant ? PressLabel.System
                            : scope.Presses.Count == 1 ? scope.Presses.Single()
                            : throw Bad($"Say which press: customProperties['{PressLabel.Property}']."));
                if (!scope.CanChange(label)) throw Forbidden("You may not make a workflow for that press.");
            }

            if (properties is null)
            {
                Remove(model, "customProperties");
                model["customProperties"] = properties = [];
            }
            Remove(properties, PressLabel.Property);
            properties[PressLabel.Property] = label;

            // The tenant is the request's; read-only and system marks are the host's.
            Remove(model, "tenantId");
            Remove(model, "isReadonly");
            Remove(model, "isSystem");
            // A reusable workflow appears in every author's list of activities, whatever its press.
            if (Find(model, "options")?.Value is JsonObject options &&
                Find(options, "usableAsActivity")?.Value is JsonValue reusable && reusable.ToString() == "true")
                throw Forbidden("Reusable workflows are not available.");

            var root = Find(model, "root")?.Value?.ToJsonString();
            var restricted = label != PressLabel.System || !scope.Tenant;
            if (await definitions.RefusedAsync(root, restricted, Ct) is { } why) throw Forbidden(why);
            // Without activities Elsa keeps the stored ones: a press author's publish must not put those into effect.
            if (root is null)
                foreach (var version in versions.Where(v => v.IsLatest))
                    if (await definitions.RefusedAsync(version.StringData, restricted, Ct) is { } stored)
                        throw Forbidden(stored);
            WriteBody();
        }

        // ---- lists, cut down to what the caller may see

        /// <summary>
        /// Asks Elsa for the whole list, keeps what the caller may see, then pages that: neither the rows nor the count
        /// say anything about another press.
        /// </summary>
        public async Task ListAsync(RequestDelegate endpoint)
        {
            int? page = null, size = null;
            var query = new QueryBuilder();
            foreach (var (name, values) in context.Request.Query)
            {
                if (name.Equals("page", StringComparison.OrdinalIgnoreCase)) page = Number(values);
                else if (name.Equals("pageSize", StringComparison.OrdinalIgnoreCase)) size = Number(values);
                else foreach (var value in values) query.Add(name, value ?? string.Empty);
            }
            context.Request.QueryString = query.ToQueryString();
            context.Request.Query = new QueryCollection(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(context.Request.QueryString.Value));
            if (_body is not null)
            {
                page ??= int.TryParse(Find(_body, "page")?.Value?.ToString(), out var p) ? p : null;
                size ??= int.TryParse(Find(_body, "pageSize")?.Value?.ToString(), out var s) ? s : null;
                Remove(_body, "page");
                Remove(_body, "pageSize");
                WriteBody();
            }

            var original = context.Response.Body;
            using var captured = new MemoryStream();
            context.Response.Body = captured;
            try { await endpoint(context); }
            finally { context.Response.Body = original; }

            if (context.Response.StatusCode != StatusCodes.Status200OK)
            {
                captured.Position = 0;
                await captured.CopyToAsync(original, Ct);
                return;
            }

            if (JsonNode.Parse(captured.ToArray()) is not JsonObject answer || Find(answer, "items")?.Value is not JsonArray items)
            {
                context.Response.ContentLength = null;
                await RefuseAsync(context, 403, "The list could not be checked.");
                return;
            }

            var instances = route.Touches == Touches.InstanceList;
            var bound = instances
                ? await BoundAsync(items.OfType<JsonObject>().Select(i => Text(i, "id")).OfType<string>().ToList())
                : [];
            var seeing = Scope;
            var visible = new List<JsonNode>();
            foreach (var item in items.ToList())
            {
                if (item is not JsonObject entry || Text(entry, DefinitionId) is not { } id) continue;
                // No post's run is listed to a press: each would need Content's yes, and the count must not tell of the
                // others. A press's user opens one from its post.
                if (instances && (Text(entry, "id") is not { } run || bound.Contains(run))) continue;
                var (label, isShipped) = await DefinitionAsync(id);
                if (label is null) continue;
                if (instances
                        ? label == PressLabel.System || !seeing.Presses.Contains(label)
                        : !seeing.CanRead(label, isShipped))
                    continue;
                visible.Add(item);
            }

            items.Clear();
            foreach (var item in size is > 0 ? visible.Skip((page ?? 0) * size.Value).Take(size.Value) : visible)
                items.Add(item);
            if (Find(answer, "totalCount") is { } total) answer[total.Key] = visible.Count;

            var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
            context.Response.ContentLength = bytes.Length;
            await original.WriteAsync(bytes, Ct);
        }

        private static int? Number(StringValues values) => int.TryParse(values.FirstOrDefault(), out var number) ? number : null;
    }
}
