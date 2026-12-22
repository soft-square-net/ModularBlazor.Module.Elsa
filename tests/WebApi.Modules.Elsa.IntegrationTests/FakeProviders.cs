using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using soft.square.net.WebApi.Contracts.Workflows;

namespace soft.square.net.WebApi.Modules.Elsa.IntegrationTests;

/// <summary>One request the engine sent for a provider, with the client whose token it carried.</summary>
internal sealed record ProviderCall(string Client, string? Tenant, string Method, string Path, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();
}

/// <summary>
/// The identity service, the gateway's catalog and one provider, <c>leave</c> of domain <c>hr</c>, as far as the engine
/// sees them. A token is the client's id, so every request shows whose it was.
/// </summary>
internal sealed class FakeProviders : HttpMessageHandler
{
    public const string Module = "leave";
    public const string Domain = "hr";
    public const string DomainClient = "hr-engine";
    public const string CatalogClient = "catalog-reader";
    public const string DecisionPermission = "leave.request.approve";

    private readonly Lock _gate = new();

    public List<ProviderCall> Calls { get; } = [];
    public List<string> TokensAsked { get; } = [];

    /// <summary>Whether the catalog lists the provider.</summary>
    public bool Active { get; set; } = true;

    public List<WorkflowDefinitionFile> Definitions { get; } = [];

    /// <summary>What confirm answers for an occurrence; one it does not know gets 404.</summary>
    public Dictionary<string, Func<WorkflowEventConfirmRequest, WorkflowEventConfirmation>> Occurrences { get; } = [];

    /// <summary>What a command route answers.</summary>
    public Func<WorkflowCommandEnvelope, string, (HttpStatusCode, object)> Command { get; set; } =
        (envelope, action) => (HttpStatusCode.OK,
            new WorkflowCommandResponse(action switch { "approve" => "approved", "reject" => "rejected", _ => "done" }, envelope.ExpectedVersion + 1));

    public IReadOnlyList<ProviderCall> ModuleCalls
    {
        get { lock (_gate) return Calls.Where(c => c.Path.StartsWith($"/api/{Module}/", StringComparison.Ordinal)).ToList(); }
    }

    public IReadOnlyList<ProviderCall> Commands =>
        ModuleCalls.Where(c => !c.Path.Contains("/confirm-") && !c.Path.EndsWith("/approvers")).ToList();

    public IReadOnlyList<ProviderCall> ApproverCalls => ModuleCalls.Where(c => c.Path.EndsWith("/approvers")).ToList();

    /// <summary>What the approvers route answers; the module declares one only while this is set.</summary>
    public Func<WorkflowApproversRequest, (HttpStatusCode, object)>? Approvers { get; set; }

    /// <summary>The permission the manifest says deciding "approve" takes.</summary>
    public string ApprovePermission { get; set; } = DecisionPermission;

    /// <summary>The start occurrence the module confirms, keeping the first run id offered.</summary>
    public void Submitted(string occurrence, string record, string definition, string area = "unit:people",
        object? payload = null)
    {
        string? run = null;
        Occurrences[occurrence] = request => new WorkflowEventConfirmation(run ??= request.RunId, record, area, definition,
            JsonSerializer.SerializeToElement(payload ?? new { reason = "holiday", version = 1 }));
    }

    /// <summary>The record was changed and now has this version.</summary>
    public void Changed(string occurrence, string record, long version, string area = "unit:people") =>
        Occurrences[occurrence] = request => new WorkflowEventConfirmation(request.RunId, record, area,
            Payload: JsonSerializer.SerializeToElement(new { version }));

    public void Withdrawn(string occurrence, string record, string area = "unit:people") =>
        Occurrences[occurrence] = request => new WorkflowEventConfirmation(request.RunId, record, area);

    private static IReadOnlyDictionary<string, string> Titles(string en) =>
        new Dictionary<string, string> { ["en"] = en, ["ar"] = en };

    private static JsonElement Schema(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public WorkflowProviderCatalog Catalog()
    {
        var workflows = new ModuleWorkflows(new WorkflowDomain(Domain, Titles("People")), "leave.workflow.command")
        {
            RecordTypes = [new WorkflowRecordType("request", Titles("Leave request"))],
            Actions =
            [
                new WorkflowActionDefinition("approve", 1, "request", "workflow/requests/{id}/approve", Titles("Approve the request"),
                    [new WorkflowOutcome("approved", Titles("Approved")), new WorkflowOutcome("refused", Titles("Refused"))])
                {
                    InputSchema = Schema(
                        """{"type":"object","properties":{"note":{"type":"string"},"paid_days":{"type":"integer"}},"required":["note"]}"""),
                    DecisionPermission = ApprovePermission, DecisionRequired = true,
                    ApproversPath = Approvers is null ? null : "workflow/requests/{id}/approvers"
                },
                new WorkflowActionDefinition("reject", 1, "request", "workflow/requests/{id}/reject", Titles("Reject the request"),
                    [new WorkflowOutcome("rejected", Titles("Rejected"))])
                {
                    InputSchema = Schema(
                        """{"type":"object","properties":{"reason":{"type":"string"},"comment":{"type":"string"}},"required":["reason"]}"""),
                    DecisionPermission = ApprovePermission, DecisionRequired = true
                },
                .. Approvers is null ? Array.Empty<WorkflowActionDefinition>() : [new WorkflowActionDefinition("escalate", 1,
                    "request", "workflow/requests/{id}/escalate", Titles("Escalate"),
                    [new WorkflowOutcome("approved", Titles("Approved"))])
                {
                    DecisionPermission = "leave.request.escalate", DecisionRequired = true
                }],
                new WorkflowActionDefinition("remind", 1, "request", "workflow/requests/{id}/remind", Titles("Remind"),
                    [new WorkflowOutcome("done", Titles("Done"))])
            ],
            Events =
            [
                new WorkflowEventDefinition("submitted", 1, "request", WorkflowEventKinds.Start,
                    "workflow/requests/{id}/confirm-submitted", Titles("Submitted"))
                {
                    PayloadSchema = Schema(
                        """{"type":"object","properties":{"reason":{"type":"string"},"version":{"type":"integer"}},"required":["reason"]}""")
                },
                new WorkflowEventDefinition("withdrawn", 1, "request", WorkflowEventKinds.Signal,
                    "workflow/requests/{id}/confirm-withdrawn", Titles("Withdrawn")),
                new WorkflowEventDefinition("changed", 1, "request", WorkflowEventKinds.Signal,
                    "workflow/requests/{id}/confirm-changed", Titles("Changed"))
                {
                    PayloadSchema = Schema("""{"type":"object","properties":{"version":{"type":"integer"}}}""")
                }
            ]
        };
        var providers = Active ? new[] { new WorkflowProvider(Module, "1.0.0", workflows, Definitions.ToList()) } : [];
        return new WorkflowProviderCatalog(
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(providers, JsonSerializerOptions.Web))), providers);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        lock (_gate)
        {
            if (path == "/connect/token")
            {
                var client = body.Split('&').Select(p => p.Split('=')).First(p => p[0] == "client_id")[1];
                TokensAsked.Add(client);
                return Answer(HttpStatusCode.OK, new { access_token = client, expires_in = 3600 });
            }

            var tenant = request.Headers.TryGetValues("X-Tenant", out var values) ? values.Single() : null;
            Calls.Add(new ProviderCall(request.Headers.Authorization!.Parameter!, tenant, request.Method.Method, path, body));

            if (path == WorkflowProviderCatalog.Route)
            {
                var catalog = Catalog();
                var tag = $"\"{catalog.Revision}\"";
                if (request.Headers.IfNoneMatch.Any(t => t.Tag == tag)) return new HttpResponseMessage(HttpStatusCode.NotModified);
                var answer = Answer(HttpStatusCode.OK, catalog);
                answer.Headers.ETag = new EntityTagHeaderValue(tag);
                return answer;
            }

            var parts = path.Split('/'); // "", api, leave, workflow, requests, {id}, {name}
            if (!Active || parts.Length != 7) return Answer(HttpStatusCode.NotFound, new { title = "no route" });
            if (parts[6].StartsWith("confirm-", StringComparison.Ordinal))
            {
                var asked = JsonSerializer.Deserialize<WorkflowEventConfirmRequest>(body, JsonSerializerOptions.Web)!;
                return Occurrences.TryGetValue(asked.Occurrence, out var confirm)
                    ? Answer(HttpStatusCode.OK, confirm(asked))
                    : Answer(HttpStatusCode.NotFound, new { code = WorkflowRefusal.Event });
            }

            if (parts[6] == "approvers")
            {
                if (Approvers is null) return Answer(HttpStatusCode.NotFound, new { title = "no route" });
                var (said, with) = Approvers(
                    JsonSerializer.Deserialize<WorkflowApproversRequest>(body, JsonSerializerOptions.Web)!);
                return Answer(said, with);
            }

            var envelope = JsonSerializer.Deserialize<WorkflowCommandEnvelope>(body, JsonSerializerOptions.Web)!;
            var (status, result) = Command(envelope, parts[6]);
            return Answer(status, result);
        }
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json")
    };
}
