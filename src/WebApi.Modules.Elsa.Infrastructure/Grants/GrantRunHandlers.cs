using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Mediator.Contracts;
using Elsa.Workflows;
using Elsa.Workflows.Management.Notifications;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

/// <summary>A run that is over, or failed, gives back what it granted as soon as the engine saves it so.</summary>
internal sealed class RevokeGrantsOfEndedRuns(RunGrants grants, ITenantAccessor tenant,
    ILogger<RevokeGrantsOfEndedRuns> logger) : INotificationHandler<WorkflowInstanceSaved>
{
    public async Task HandleAsync(WorkflowInstanceSaved notification, CancellationToken cancellationToken)
    {
        var instance = notification.WorkflowInstance;
        if (instance.Status != WorkflowStatus.Finished && instance.SubStatus != WorkflowSubStatus.Faulted) return;
        if (tenant.TenantId is not { Length: > 0 }) return;
        try
        {
            await grants.ReconcileAsync(instance.Id, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The save must not fail for this; the sweep tries again, and every grant ends with its shift anyway.
            logger.LogWarning(exception, "The grants of ended workflow instance {InstanceId} were not taken back yet.",
                instance.Id);
        }
    }
}

/// <summary>
/// Refuses to publish a workflow whose "Grant permission" step grants something no workflow may grant. The permission
/// must be written in the activity, so that whoever publishes it sees what is handed out.
/// </summary>
internal sealed class ValidateGrantPermission(IActivityVisitor visitor, GrantPolicy policy)
    : INotificationHandler<WorkflowDefinitionValidating>
{
    public async Task HandleAsync(WorkflowDefinitionValidating notification, CancellationToken cancellationToken)
    {
        var root = await visitor.VisitAsync(notification.Workflow, cancellationToken);
        foreach (var activity in root.Flatten().Select(node => node.Activity).OfType<RunGrantPermission>().Distinct())
        {
            var expression = activity.Permission?.Expression;
            var problem = expression is null || expression.Type is not ("Literal" or "Object" or "Json") ||
                          Convert.ToString(expression.Value)?.Trim() is not { Length: > 0 } permission
                ? "Write the permission in the activity; it cannot be computed."
                : policy.Refusal(permission);
            if (problem is null) continue;
            var name = string.IsNullOrWhiteSpace(activity.Name) ? activity.Id : activity.Name;
            notification.ValidationErrors.Add(new WorkflowValidationError($"Grant permission '{name}': {problem}", activity.Id));
        }
    }
}
