using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Workflows;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>
/// An activity of a run bound to a post. What it acts on (the post, its press, the run's id, a content's run's one
/// content, the Section) comes from the run's binding, which the engine wrote when it started the run: no input names
/// any of them, so a workflow cannot point the activity at anything else. In a run without a binding it faults.
/// <para>It changes a post only through Content's workflow commands, and sends each one so that it can be sent again.</para>
/// </summary>
public abstract class RunActivity : NewsroomActivity
{
    /// <summary>The name every one of these activities has in a workflow starts with this.</summary>
    public const string TypePrefix = "SoftSquare.Newsroom.";

    internal static async Task<RunBindingRow> BindingAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await context.GetRequiredService<IRunBindings>()
            .FindAsync(Notify.TenantOf(context), context.WorkflowExecutionContext.Id, ct);
        // Bound to the workflow it was started with: another one run under the same instance id gets nothing.
        return binding is not null &&
               binding.DefinitionId == context.WorkflowExecutionContext.Workflow.Identity.DefinitionId
            ? binding
            : throw new InvalidOperationException(
                "This activity works only in a run the engine started for a post; this run was not.");
    }

    /// <summary>The binding of the post's main run: a content's run does not move the post.</summary>
    private protected static async Task<RunBindingRow> PostRunAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await BindingAsync(context, ct);
        return binding.ContentId is null
            ? binding
            : throw new InvalidOperationException("This activity belongs in the post's workflow, not in a content's.");
    }

    private protected static async Task<RunBindingRow> ContentRunAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await BindingAsync(context, ct);
        return binding.ContentId is not null
            ? binding
            : throw new InvalidOperationException("This activity belongs in a content's workflow, not in the post's.");
    }

    /// <summary>The run's post as Content has it now; refused when it is no longer of the run's press or run.</summary>
    private protected static async Task<PostSnapshot> RunPostAsync(ActivityExecutionContext context, RunBindingRow binding,
        CancellationToken ct)
    {
        var post = await context.GetRequiredService<ContentModuleApi>().PostAsync(binding.PostId, ct)
            ?? throw new PlatformUnavailableException($"Content does not serve post {binding.PostId}.");
        if (!string.Equals(post.PressId, binding.PressId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Post {post.Id} is not of the run's press '{binding.PressId}'.");
        if (post.RunId is not null && !string.Equals(post.RunId, binding.RootInstanceId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Post {post.Id} belongs to another workflow run.");
        return post;
    }

    /// <summary>
    /// The post once Content has it bound to this run; null while Content refuses (it may not have heard of the project
    /// yet, or the tenant's workflow commands are off): the activity tries again.
    /// </summary>
    private protected static async Task<PostSnapshot?> BoundPostAsync(ActivityExecutionContext context, RunBindingRow binding,
        CancellationToken ct)
    {
        var post = await RunPostAsync(context, binding, ct);
        if (post.RunId is not null) return post;

        var answer = await SendAsync(context, binding, new WorkflowCommandBody(
            "bind:" + binding.RootInstanceId, "bind-run", post.Version) { ProjectId = binding.ProjectId }, ct);
        if (!answer.IsSuccess)
        {
            Log(context).LogWaitsToBind(binding.PostId, (int)answer.Status, answer.Reason());
            context.JournalData["Waiting"] = answer.Reason();
            return null;
        }

        return await RunPostAsync(context, binding, ct);
    }

    /// <summary>Sends a command as the run: the run's id and the post's press are the binding's.</summary>
    private protected static Task<PlatformAnswer> SendAsync(ActivityExecutionContext context, RunBindingRow binding,
        WorkflowCommandBody command, CancellationToken ct) =>
        context.GetRequiredService<ContentModuleApi>().CommandAsync(binding.PostId,
            command with { RunId = binding.RootInstanceId, PressId = binding.PressId }, ct);

    /// <summary>Whether Content may take the same command later: nothing about it is decided yet.</summary>
    private protected static bool IsPassing(PlatformAnswer answer) =>
        answer.Status == HttpStatusCode.Conflict &&
        (answer.Body.Contains("switched off", StringComparison.OrdinalIgnoreCase) ||
         answer.Body.Contains("being carried out", StringComparison.OrdinalIgnoreCase) ||
         answer.Body.Contains("try again", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// An id for a command without a person: the same step on the same version is the same command, so that sending it
    /// again after a crash changes nothing.
    /// </summary>
    private protected static string CommandId(ActivityExecutionContext context, string step, int version) =>
        "cmd:" + Digest(context.WorkflowExecutionContext.Id, context.Id, step,
            version.ToString(CultureInfo.InvariantCulture));

    private protected static string Digest(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(parts.Select(p => $"{p.Length}:{p}")))))[..32];

    /// <summary>When a task that starts now is due: the section's processing time, never after the post's end.</summary>
    private protected static async Task<DateTimeOffset> DueAsync(ActivityExecutionContext context, RunBindingRow binding,
        Guid? unitId, CancellationToken ct)
    {
        var minutes = await context.GetRequiredService<ContentModuleApi>().ProcessingMinutesAsync(binding.PressId, unitId, ct);
        var due = Now(context).AddMinutes(minutes);
        return binding.EndsAt is { } end && end < due ? end : due;
    }

    private protected static bool Once(ActivityExecutionContext context, string flag)
    {
        if (context.GetProperty<string>(flag) is not null) return false;
        context.SetProperty(flag, "done");
        return true;
    }

    /// <summary>The checked-in leads of the unit's running shifts.</summary>
    private protected static async Task<IReadOnlyList<string>> LeadsAsync(ActivityExecutionContext context, Guid unitId,
        CancellationToken ct) =>
        (await context.GetRequiredService<ShiftsModuleApi>().RunningAsync(unitId, ct))
        .SelectMany(s => s.Rota).Where(m => m.IsLead).Select(m => m.UserId).Distinct().ToList();

    /// <summary>The managers of the unit, or of the nearest unit above it that has one.</summary>
    private protected static async Task<IReadOnlyList<string>> ManagersAsync(ActivityExecutionContext context, Guid unitId,
        CancellationToken ct)
    {
        var organization = context.GetRequiredService<OrganizationModuleApi>();
        for (var current = await organization.UnitAsync(unitId, ct); current is not null;
             current = current.ParentId is { } parent ? await organization.UnitAsync(parent, ct) : null)
        {
            var managers = (await organization.MembersAsync(current.Id, ct))
                .Where(m => string.Equals(m.PositionKey, "manager", StringComparison.OrdinalIgnoreCase))
                .Select(m => m.Subject).Distinct().ToList();
            if (managers.Count > 0) return managers;
        }

        return [];
    }

    private protected static async Task TellAsync(ActivityExecutionContext context, IEnumerable<string> people, string type,
        RunBindingRow binding, object? more, CancellationToken ct)
    {
        var messenger = context.GetRequiredService<ILiveMessenger>();
        var payload = JsonSerializer.SerializeToElement(
            new { projectId = binding.ProjectId, postId = binding.PostId, contentId = binding.ContentId, more },
            JsonSerializerOptions.Web);
        var told = 0;
        foreach (var person in people.Distinct(StringComparer.Ordinal))
        {
            await messenger.ToUserAsync(Notify.TenantOf(context), person, type, payload, ct);
            told++;
        }

        if (told == 0) Log(context).LogNobodyToTell(context.WorkflowExecutionContext.Id);
        context.AddExecutionLogEntry("Told", $"{type}: {told}");
    }

    /// <summary>
    /// The alerts of a late task, each once: when it is due its holder (or the shift's leads), then the shift's leads,
    /// then the manager. Nothing is reassigned, cancelled or published. Returns when to look again for the next one.
    /// </summary>
    private protected static async Task<DateTimeOffset?> EscalateAsync(ActivityExecutionContext context,
        RunBindingRow binding, DateTimeOffset due, TimeSpan leadAfter, TimeSpan managerAfter, string? holder, Guid? unitId,
        CancellationToken ct)
    {
        var now = Now(context);
        (string Flag, DateTimeOffset At)[] stages =
            [("alertHolder", due), ("alertLead", due + leadAfter), ("alertManager", due + managerAfter)];
        foreach (var (flag, at) in stages)
        {
            if (now < at) continue;
            if (context.GetProperty<string>(flag) is not null) continue;
            var unit = unitId ?? binding.SectionId;
            IReadOnlyList<string> people = flag switch
            {
                "alertHolder" => holder is { Length: > 0 } ? [holder] : await LeadsAsync(context, unit, ct),
                "alertLead" => await LeadsAsync(context, unit, ct),
                _ => await ManagersAsync(context, unit, ct)
            };
            await TellAsync(context, people, Deadline.MissedNotification, binding, new { due, stage = flag }, ct);
            context.SetProperty(flag, "done");
        }

        return stages.Where(s => now < s.At).Select(s => (DateTimeOffset?)s.At).FirstOrDefault();
    }

    /// <summary>A role's task with nobody on shift: the manager hears of it at once, once.</summary>
    private protected static async Task AlertIfNobodyOnShiftAsync(ActivityExecutionContext context, RunBindingRow binding,
        Guid unitId, CancellationToken ct)
    {
        var running = await context.GetRequiredService<ShiftsModuleApi>().RunningAsync(unitId, ct);
        if (running.Any(s => s.Rota.Any(m => m is { CheckedInAt: not null, CheckedOutAt: null }))) return;
        if (!Once(context, "alertNobody")) return;
        await TellAsync(context, await ManagersAsync(context, unitId, ct), "workflow.nobody-on-shift", binding,
            new { unitId }, ct);
    }

    /// <summary>A wait on the run's post.</summary>
    private protected static WaitStep OnPost(RunBindingRow binding, params string[] more) =>
        WaitStep.For([Subjects.Post(binding.PostId), Subjects.Project(binding.ProjectId), .. more]);

    /// <summary>The step's own time, else the module setting <paramref name="setting"/>, else <paramref name="hours"/>.</summary>
    private protected static TimeSpan After(ActivityExecutionContext context, Input<TimeSpan?>? input, string setting, double hours) =>
        Value(context, input) is { } given && given >= TimeSpan.Zero ? given
        : NewsroomSettings.TimeOf(context.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(), setting)
            ?? TimeSpan.FromHours(hours);
}
