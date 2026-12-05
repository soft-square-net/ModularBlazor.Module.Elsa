using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Activities;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>
/// Gives a permission on the run's own work to the step's assignee, or to a named user, while the run lasts and until
/// their shift ends (<see cref="RunGrants"/>). The activity only records the step and goes on; the module keeps the
/// grant right afterwards. No input says where: that is the run's binding.
/// <para>
/// It hands out rights, so publishing a workflow with it takes the right to manage grants (<see cref="GrantGuard"/>), and
/// it is not among the activities a press's author may use.
/// </para>
/// </summary>
[Activity("SoftSquare.Newsroom", "Newsroom run",
    "Gives a permission on the run's work to its assignee, or to a named user, until their shift ends. It follows a reassignment, and ends with the run. Publishing a workflow with it needs the right to manage grants.",
    DisplayName = "Grant permission")]
[FlowNode(Done)]
public sealed class RunGrantPermission : RunActivity
{
    public const string TypeName = TypePrefix + nameof(RunGrantPermission);
    public const string Done = "Done";

    [Input(Description = "The permission to grant, as the module setting Elsa:Grants:Permissions lists it. Written in the activity, not computed.")]
    public Input<string?> Permission { get; set; } = default!;

    [Input(DisplayName = "User id", Description = "Who gets it; empty for the step's assignee, followed when the work is reassigned.")]
    public Input<string?> UserId { get; set; } = default!;

    protected override async Task<WaitStep> StepAsync(ActivityExecutionContext context, CancellationToken ct)
    {
        var binding = await BindingAsync(context, ct);
        var permission = Value(context, Permission)?.Trim() is { Length: > 0 } given
            ? given
            : throw new InvalidOperationException("The activity needs a Permission.");
        var host = context.GetRequiredService<IRunGrantHost>();
        var tenant = Notify.TenantOf(context);
        var policy = context.GetRequiredService<GrantPolicy>();
        if (policy.Refusal(permission, await host.CatalogAsync(tenant, ct)) is { } refused)
            throw new InvalidOperationException(refused);

        var instanceId = context.WorkflowExecutionContext.Id;
        var row = new RunGrantRow
        {
            Id = Digest("grant", tenant, instanceId, context.Activity.Id),
            TenantId = tenant,
            InstanceId = instanceId,
            Permission = permission,
            UserId = Value(context, UserId)?.Trim() is { Length: > 0 } user ? user : null,
            PostId = binding.PostId,
            ProjectId = binding.ProjectId,
            ContentId = binding.ContentId,
            CreatedAt = Now(context)
        };
        await host.InStoreAsync(tenant, async (store, token) =>
        {
            await store.SetAsync(row, token);
            return true;
        }, ct);

        var held = await context.GetRequiredService<RunGrants>().ReconcileAsync(instanceId, ct, running: true);
        context.JournalData["Permission"] = permission;
        if (held == 0) context.JournalData["Waiting"] = "Nothing granted yet: nobody on a running shift has the work.";
        return WaitStep.Done(Done);
    }
}
