using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Contracts.Workflows;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Problems;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Providers;

/// <summary>
/// The one action activity: the designer shows it once for each action a listed provider declares
/// (<see cref="ProviderActivityProvider"/>), with inputs made from the action's schema and an outcome for each declared
/// one. It calls the declared route of the run's own module, through the platform's gateway, with the command envelope,
/// as the domain's identity.
/// <para>
/// A person's decision is taken from the engine's own decision tasks only: the newest question that the named Ask user
/// step of this run asked, answered with the named choice, used once. No input names a person.
/// </para>
/// </summary>
[Browsable(false)]
[Activity("SoftSquare.Providers", ProviderTypes.Category, "Asks a provider to carry out one of its declared actions.",
    DisplayName = "Provider action")]
public sealed class ProviderAction : ProviderActivity
{
    public const string DecisionStepName = nameof(DecisionStep);
    public const string DecisionChoiceName = nameof(DecisionChoice);

    [Input(DisplayName = "Decision step", Category = "Decision",
        Description = "The name or id of the Ask user step whose answer this command carries out. Written here, not computed.")]
    public Input<string?> DecisionStep { get; set; } = default!;

    [Input(DisplayName = "Decision choice", Category = "Decision",
        Description = "The choice that step must have been answered with. Written here, not computed.")]
    public Input<string?> DecisionChoice { get; set; } = default!;

    [Input(DisplayName = "Expected version", Category = "Advanced",
        Description = "Optional: the record's version to act on. Empty: the version the module last said. " +
                      "Leave empty for a step that carries out a decision: it acts on the version the person was asked about.")]
    public Input<string?> ExpectedVersion { get; set; } = default!;

    [Output(DisplayName = "Version", Description = "The record's version after the command.")]
    public Output<long>? RecordVersion { get; set; }

    [Output(DisplayName = "Output", Description = "What else the action gave back, as JSON.")]
    public Output<string?>? Result { get; set; }

    /// <summary>One command per visit of the activity: the same visit run again sends the same command.</summary>
    internal static string CommandId(string tenantId, string instanceId, string activityInstanceId) =>
        "pa:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{tenantId.Length}:{tenantId}{instanceId.Length}:{instanceId}{activityInstanceId}")))[..40];

    private protected override async ValueTask AdvanceAsync(ActivityExecutionContext context)
    {
        var ct = context.CancellationToken;
        var (module, key) = ProviderTypes.Parse(Type, ProviderTypes.ActionPrefix)
            ?? throw new InvalidOperationException($"'{Type}' is not a provider's action: use one from the list.");
        var run = await RunAsync(context, module);
        var retry = Setting(context, RetrySetting, TimeSpan.FromSeconds(30));

        var resolution = await ProviderAsync(context, run);
        if (resolution.Provider is not { } provider)
        {
            await WaitAsync(context, resolution.Problem!, retry, ProblemReasons.ModuleUnavailable);
            return;
        }

        if (provider.Provider.Workflows.Action(key, Version) is not { } action)
        {
            await WaitAsync(context, $"Module '{module}' no longer declares action '{key}' version {Version}.", retry,
                ProblemReasons.ModuleUnavailable);
            return;
        }

        if (action.RecordType != run.RecordType)
            throw new InvalidOperationException(
                $"Action '{key}' is for records of type '{action.RecordType}'; this run's record is {run.Record}.");

        var tenant = TenantOf(context);
        var board = context.GetRequiredService<IProviderBoard>();
        var commandId = CommandId(tenant, run.InstanceId, context.Id);
        var stored = await board.InStoreAsync(tenant, (store, token) => store.FindCommandAsync(commandId, token), ct);
        stored ??= await PrepareAsync(context, run, action, tenant, commandId);
        if (stored.ActionKey != key || stored.ActionVersion != Version || stored.Module != module)
            throw new InvalidOperationException($"Command {commandId} was prepared for another action.");
        var envelope = JsonSerializer.Deserialize<WorkflowCommandEnvelope>(stored.Envelope, PlatformApi.Json)!;

        var route = ProviderDirectory.Route(module, action.Path, run.RecordId)
            ?? throw new InvalidOperationException($"The declared path of action '{key}' is not a route of module '{module}'.");

        ProviderAnswer answer;
        try
        {
            answer = await context.GetRequiredService<ProviderHttp>()
                .SendAsync(provider.Identity, tenant, HttpMethod.Post, route, envelope, null, ct);
        }
        catch (PlatformUnavailableException exception)
        {
            await WaitAsync(context, $"Module '{module}' did not answer: {exception.Message}", retry,
                ProblemReasons.ModuleNoAnswer);
            return;
        }

        if (!answer.IsSuccess)
        {
            // Refusals that sending the same command again cannot change.
            if (answer.Status == HttpStatusCode.BadRequest ||
                (answer.Status == HttpStatusCode.Forbidden &&
                 answer.Code is WorkflowRefusal.Record or WorkflowRefusal.Decision) ||
                (answer.Status == HttpStatusCode.Conflict && answer.Code == WorkflowRefusal.CommandIdReused))
                throw new InvalidOperationException(
                    $"Module '{module}' refused action '{key}' ({answer.Described}){answer.Because}");
            await WaitAsync(context, $"Module '{module}' answered {answer.Described} to action '{key}'{answer.Because}",
                retry, answer.Status == HttpStatusCode.Conflict
                    ? ProblemReasons.RecordConflict
                    : ProblemReasons.ModuleRefused);
            return;
        }

        if (Read(answer.Body) is not { } response || action.Outcomes.All(o => o.Key != response.Outcome))
        {
            await WaitAsync(context, $"Module '{module}' answered action '{key}' with something it did not declare.",
                retry, ProblemReasons.ModuleAnswerUnknown);
            return;
        }

        await board.InStoreAsync(tenant, async (store, token) =>
        {
            await store.SetRecordVersionAsync(run.InstanceId, response.Version, token);
            return true;
        }, ct);
        RecordVersion?.Set(context, response.Version);
        Result?.Set(context, response.Output?.GetRawText());
        context.AddExecutionLogEntry("Commanded",
            $"Module '{module}' carried out '{key}' on {run.Record}: {response.Outcome}, version {response.Version}.");
        context.JournalData["Outcome"] = response.Outcome;
        context.JournalData["Command"] = commandId;
        await CompleteAsync(context, response.Outcome);
    }

    private static WorkflowCommandResponse? Read(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<WorkflowCommandResponse>(body, PlatformApi.Json) is { Outcome: not null } read
                ? read
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Builds the command and stores it, before anything is sent.</summary>
    private async Task<RunCommandRow> PrepareAsync(ActivityExecutionContext context, RecordRunRow run,
        WorkflowActionDefinition action, string tenant, string commandId)
    {
        var answered = await AnsweredAsync(context, run, action, tenant);
        var input = Input(context, action, answered is null ? null : DecisionSchema.Answered(answered.Task.ReadAnswer()?.Fields));
        // Before the answer is spent: a command that cannot be built leaves it unused.
        var expected = Expected(context, run, answered);
        var decision = answered is null ? null : await SpendAsync(context, answered, tenant, commandId);
        var envelope = new WorkflowCommandEnvelope(commandId, run.InstanceId, run.Record, run.Area, expected, decision, input);
        var row = new RunCommandRow
        {
            CommandId = commandId, TenantId = tenant, InstanceId = run.InstanceId, Module = run.Module,
            ActionKey = action.Key, ActionVersion = action.Version,
            Envelope = JsonSerializer.Serialize(envelope, PlatformApi.Json)
        };
        return await context.GetRequiredService<IProviderBoard>()
            .InStoreAsync(tenant, (store, token) => store.AddCommandAsync(row, token), context.CancellationToken);
    }

    /// <summary>
    /// The version the command acts on. A person's answer is about the record as it was when they were asked, so a
    /// command that carries one out expects that version: neither a newer one the module has told of since, nor one
    /// the workflow writes. A question stored before the engine kept the version is carried out as before.
    /// </summary>
    private static long Expected(ActivityExecutionContext context, RecordRunRow run, Answered? answered)
    {
        var action = (ProviderAction)context.Activity;
        var written = action.ExpectedVersion is null ? null : context.Get(action.ExpectedVersion);
        if (answered is { Task.AskedOfRecord: true })
        {
            if (!string.IsNullOrWhiteSpace(written))
                throw new InvalidOperationException(
                    $"The answer of step '{answered.Step}' is about the version that was asked about: " +
                    "leave Expected version of this step empty.");
            return answered.Task.RecordVersion ?? throw new InvalidOperationException(
                $"The module had not said which version {run.Record} had when step '{answered.Step}' asked, " +
                "so its answer cannot be sent.");
        }

        if (!string.IsNullOrWhiteSpace(written))
            return long.TryParse(written, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version)
                ? version
                : throw new InvalidOperationException($"Expected version '{written}' is not a whole number.");
        return run.RecordVersion ?? throw new InvalidOperationException(
            $"The module has not said which version {run.Record} has: set Expected version.");
    }

    /// <summary>
    /// The command's input, made from the action's input schema. A field the workflow gives no value is taken, by the same
    /// name, from the fields that the person answered in the Ask user step this command carries out
    /// (<paramref name="answered"/>), so a typed reason reaches the action as <c>input.reason</c>. A value the workflow
    /// writes wins; a field that neither gives is left out, and the schema's own check refuses it if it is required.
    /// </summary>
    private JsonElement? Input(ActivityExecutionContext context, WorkflowActionDefinition action,
        IEnumerable<KeyValuePair<string, JsonElement>>? answered)
    {
        if (action.InputSchema is null) return null;
        if (!DecisionSchema.TryRead(action.InputSchema, out var fields, out var problems))
            throw new InvalidOperationException($"The input schema of '{action.Key}' cannot be read: {string.Join(' ', problems)}");

        var answers = answered?.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        var values = new JsonObject();
        foreach (var field in fields)
        {
            JsonNode? value = null;
            if (SyntheticProperties.TryGetValue(ProviderTypes.InputName(field.Key), out var property) &&
                property is Input input)
                value = Value(field.Kind, context.Get(input.MemoryBlockReference()));
            if (value is null && answers is not null && answers.TryGetValue(field.Key, out var typed))
                value = Value(field.Kind, typed);
            if (value is not null) values[field.Key] = value;
        }

        var given = JsonSerializer.SerializeToElement(values);
        var errors = DecisionSchema.Validate(fields, given);
        return errors.Count == 0
            ? given
            : throw new InvalidOperationException($"The input of '{action.Key}' does not fit: " +
                string.Join(", ", errors.Select(e => $"{e.Field} {e.Code}")) + ".");
    }

    /// <summary>A value as the schema's kind; what cannot be one stays text, which the check then refuses.</summary>
    private static JsonNode? Value(DecisionFieldKind kind, object? value)
    {
        var text = value switch
        {
            null => null,
            bool flag => flag ? "true" : "false",
            DateTimeOffset moment => moment.ToString("O", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
            JsonElement element => element.GetRawText(),
            _ => value.ToString()
        };
        if (string.IsNullOrWhiteSpace(text)) return null;
        return kind switch
        {
            DecisionFieldKind.Boolean when bool.TryParse(text, out var flag) => JsonValue.Create(flag),
            DecisionFieldKind.Integer or DecisionFieldKind.Number
                when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) =>
                JsonValue.Create(number),
            _ => JsonValue.Create(text)
        };
    }

    /// <summary>A question of this run that was answered with the choice this step carries out.</summary>
    private sealed record Answered(DecisionTaskRow Task, string Person, string Step);

    /// <summary>
    /// The answer the command would carry, from this run's own decision tasks. Null when the workflow names no decision
    /// step. It is not spent yet.
    /// </summary>
    private async Task<Answered?> AnsweredAsync(ActivityExecutionContext context, RecordRunRow run,
        WorkflowActionDefinition action, string tenant)
    {
        var step = Text(context, DecisionStep);
        var choice = Text(context, DecisionChoice);
        if (step is null && choice is null)
            return action.DecisionRequired
                ? throw new InvalidOperationException($"Action '{action.Key}' carries out a person's decision: name the step.")
                : null;
        if (action.DecisionPermission is null)
            throw new InvalidOperationException($"Action '{action.Key}' takes no decision.");
        if (step is null || choice is null)
            throw new InvalidOperationException("A decision needs both the step and the choice.");

        var asked = AskStep(context.WorkflowExecutionContext.Nodes.Select(n => n.Activity), step)
            ?? throw new InvalidOperationException($"There is not exactly one Ask user step '{step}' in this workflow.");
        var decisions = context.GetRequiredService<IDecisionBoard>();
        var task = await decisions.InStoreAsync(tenant,
            (store, token) => store.LatestOfStepAsync(run.InstanceId, asked.Id, token), context.CancellationToken);
        if (task is not { State: DecisionTaskState.Answered, AnsweredBy: { Length: > 0 } person } ||
            task.Choice != choice)
            throw new InvalidOperationException($"Step '{step}' was not answered '{choice}': nobody decided '{action.Key}'.");
        // An approvers' answer was checked against one permission: it decides only what takes that permission.
        if (task.Approvers is not null && task.AssigneePermission != action.DecisionPermission)
            throw new InvalidOperationException(
                $"Step '{step}' asked who holds '{task.AssigneePermission}'; action '{action.Key}' takes " +
                $"'{action.DecisionPermission}'.");
        return new Answered(task, person, step);
    }

    /// <summary>The decision the command carries: the answer, spent for this command.</summary>
    private static async Task<WorkflowCommandDecision> SpendAsync(ActivityExecutionContext context, Answered answered,
        string tenant, string commandId)
    {
        var used = await context.GetRequiredService<IDecisionBoard>().InStoreAsync(tenant,
            (store, token) => store.UseAsync(answered.Task.Id, commandId, token), context.CancellationToken);
        return used == commandId
            ? new WorkflowCommandDecision(answered.Person, answered.Task.Id)
            : throw new InvalidOperationException($"The answer of step '{answered.Step}' was already used: ask again.");
    }

    /// <summary>The one Ask user step with this id, else the one with this name.</summary>
    internal static AskUser? AskStep(IEnumerable<IActivity> activities, string step)
    {
        var all = activities.OfType<AskUser>().Distinct().ToList();
        if (all.FirstOrDefault(a => a.Id == step) is { } byId) return byId;
        return all.Where(a => a.Name == step).ToList() is [var one] ? one : null;
    }

    private static string? Text(ActivityExecutionContext context, Input<string?>? input) =>
        input is null || context.Get(input) is not { } text || string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
