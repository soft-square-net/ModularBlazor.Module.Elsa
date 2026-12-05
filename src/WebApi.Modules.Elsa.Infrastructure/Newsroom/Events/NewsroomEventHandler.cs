using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Contracts.Messaging;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Events;

/// <summary>
/// Turns the events the module subscribes to into work for Elsa, as the event's tenant. It throws when that work fails,
/// so the host delivers the event again. Everything it does is safe to do again: the inbox row is in the tenant's
/// database and Elsa's changes are not part of that transaction.
/// </summary>
internal sealed class NewsroomEventHandler(IElsaRunner engine) : IIntegrationEventHandler
{
    public Task HandleAsync(IntegrationEnvelope envelope, CancellationToken ct) =>
        engine.RunInTenantAsync(envelope.TenantId, async (services, token) =>
        {
            var workflows = services.GetRequiredService<NewsroomWorkflows>();
            if (envelope.Type is NewsroomEventTypes.ProjectApproved or NewsroomEventTypes.ProjectBindingAvailable)
            {
                await workflows.StartProjectAsync(ProjectApproved.Read(envelope.Data), token);
                return true;
            }

            // A project that has no workflow gets one now; one that waits for the moderator hears about it.
            if (envelope.Type == NewsroomEventTypes.ProjectReapproved)
                await workflows.StartProjectAsync(ProjectApproved.Read(envelope.Data), token);

            if (envelope.Type == NewsroomEventTypes.ProjectStateChanged &&
                EventData.Text(envelope.Data, "state") is { } state && ProjectStates.Is(state, ProjectStates.Killed) &&
                EventData.Guid(envelope.Data, "projectId") is { } killed)
            {
                await workflows.CancelProjectAsync(killed, token);
                // After the cancel, so that no workflow schedules the post again.
                await services.GetRequiredService<KilledProjectSchedule>().UnscheduleAsync(killed, token);
                return true;
            }

            var subjects = Subjects.Of(envelope);
            foreach (var subject in subjects)
                await workflows.SignalAsync(subject, token);
            // After the workflows moved: a reassignment, a check-out or a shift's end changes who holds a grant.
            await services.GetRequiredService<RunGrants>().OnSubjectsAsync(subjects, token);
            return true;
        }, ct);
}
