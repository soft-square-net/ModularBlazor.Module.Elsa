using System.Runtime.CompilerServices;
using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>The declared action whose approvers a question asks.</summary>
/// <param name="Permission">What the manifest says deciding it takes. The module's answer cannot name another.</param>
internal sealed record ApproverAction(string Key, int Version, string Permission);

/// <summary>
/// The module's say about a record now: the rule as JSON and whether it refuses the asked choice, or why there is none.
/// </summary>
internal sealed record ApproverReply(string? Rule, string? Permission, bool Refused, string? Problem)
{
    public static ApproverReply Failed(string problem) => new(null, null, false, problem);
}

/// <summary>
/// Asks a record's module who may decide about it: its declared approvers route, as the domain's identity, in the run's
/// tenant, about the record the run is bound to. Whatever goes wrong is a reply with a problem, never a rule. Only for a
/// platform that has the contracts (<see cref="ApproverSupport"/>). In the engine's container.
/// </summary>
internal sealed class RecordApproversClient(ProviderDirectory directory, ProviderHttp http, IProviderBoard board)
{
    public async Task<RecordRunRow?> RunAsync(string tenantId, string instanceId, CancellationToken ct) =>
        await board.FindRunAsync(tenantId, instanceId, ct);

    /// <param name="userId">With <paramref name="choice"/>: whose answer is about to be accepted.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task<ApproverReply> AskAsync(string tenantId, RecordRunRow run, string actionKey, int actionVersion,
        string? userId, string? choice, CancellationToken ct)
    {
        await directory.RefreshAsync(ct);
        var resolution = directory.Resolve(run.Domain, run.Module);
        if (resolution.Provider is not { } provider) return ApproverReply.Failed(resolution.Problem!);
        if (provider.Provider.Workflows.Action(actionKey, actionVersion) is not
            { ApproversPath: { } path, DecisionPermission: { } permission } action || action.RecordType != run.RecordType)
            return ApproverReply.Failed(
                $"Module '{run.Module}' no longer declares who approves '{actionKey}' version {actionVersion}.");
        var route = ProviderDirectory.Route(run.Module, path, run.RecordId);
        if (route is null)
            return ApproverReply.Failed($"The declared approvers path of '{actionKey}' is not a route of module '{run.Module}'.");

        ProviderAnswer answer;
        try
        {
            answer = await http.SendAsync(provider.Identity, tenantId, HttpMethod.Post, route,
                new WorkflowApproversRequest(run.InstanceId, run.Record, run.Area, userId, choice), null, ct);
        }
        catch (PlatformUnavailableException exception)
        {
            return ApproverReply.Failed($"Module '{run.Module}' did not answer: {exception.Message}");
        }

        if (!answer.IsSuccess)
            return ApproverReply.Failed(
                $"Module '{run.Module}' answered {answer.Described} about who approves '{actionKey}'{answer.Because}");
        try
        {
            var response = JsonSerializer.Deserialize<WorkflowApproversResponse>(answer.Body, PlatformApi.Json);
            return response?.Levels is not null && response.ToRule(action) is { } rule
                ? new ApproverReply(JsonSerializer.Serialize(rule, JsonSerializerOptions.Web), permission, response.Refused, null)
                : ApproverReply.Failed($"Module '{run.Module}' named approvers that cannot be used.");
        }
        catch (JsonException)
        {
            return ApproverReply.Failed($"Module '{run.Module}' answered about its approvers with something unreadable.");
        }
    }
}

/// <summary>
/// Which declared action "Approvers of this record" means in one workflow, the same when it is published and when it
/// runs: the version of the steps that spend the answer, else the highest declared one that says who approves. Every
/// step that spends the answer has to take the same decision permission. Only for a platform that has the contracts
/// (<see cref="ApproverSupport"/>).
/// </summary>
internal static class ApproverActions
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static (ApproverAction? Action, string? RecordType, string? Problem) Resolve(string key, AskUser asking,
        IReadOnlyCollection<IActivity> activities, ModuleWorkflows workflows)
    {
        var spending = new List<(string Key, int Version)>();
        foreach (var step in activities.OfType<ProviderAction>())
            if (Written(step.DecisionStep) is { } name &&
                ReferenceEquals(ProviderAction.AskStep(activities, name), asking) &&
                ProviderTypes.Parse(step.Type, ProviderTypes.ActionPrefix) is { } parsed)
                spending.Add((parsed.Key, step.Version));

        var versions = spending.Where(s => s.Key == key).Select(s => s.Version).Distinct().ToList();
        if (versions.Count > 1)
            return (null, null, $"Steps of two versions of '{key}' use this answer: use one version.");
        var action = versions is [var used]
            ? workflows.Action(key, used)
            : workflows.Actions.Where(a => a.Key == key && a.ApproversPath is not null).MaxBy(a => a.Version);
        if (action is not { ApproversPath: not null, DecisionPermission: { } permission })
            return (null, null, $"The module declares no action '{key}' that says who approves it.");

        foreach (var (other, version) in spending)
            if (workflows.Action(other, version)?.DecisionPermission != permission)
                return (null, null,
                    $"Action '{other}' uses this answer and takes another decision permission than '{key}'.");

        return (new ApproverAction(action.Key, action.Version, permission), action.RecordType, null);
    }

    private static string? Written(Input<string?>? input) =>
        input?.Expression?.Value?.ToString() is { Length: > 0 } text ? text.Trim() : null;
}
