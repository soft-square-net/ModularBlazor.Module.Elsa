using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

/// <summary>The caller's workflow grants, and whether the press filter is on.</summary>
internal sealed record RunViewer(PressAccess Access, bool PressFilter);

/// <summary>
/// Whether Elsa's API will let a caller draw one run: read the run, and read the workflow it runs. It only answers what
/// <see cref="ElsaWorkflowPermissionMiddleware"/> and <see cref="ElsaPressFilter"/> decide on the viewer's calls, so that
/// a button is offered only where the viewer works; it grants nothing and guards nothing, they do. The integration tests
/// hold it to what those two answer.
/// </summary>
internal static class RunViewerRights
{
    /// <param name="runPress">The press the run is bound to; null for a run without a binding.</param>
    /// <param name="definitionLabel">The workflow's label; null when it is gone or its versions disagree.</param>
    /// <param name="shippedDefault">The workflow is one that ships with the module.</param>
    public static bool MayDraw(RunViewer viewer, string? runPress, string? definitionLabel, bool shippedDefault)
    {
        var (view, run) = (viewer.Access.View, viewer.Access.Run);
        // Without the filter: reading a run takes workflow.run, reading its workflow workflow.view, and the POST the
        // viewer reads the activity executions with counts as a change, which takes workflow.design. All tenant-wide.
        if (!viewer.PressFilter) return view.Tenant && run.Tenant && viewer.Access.Design.Tenant;

        var press = runPress ?? definitionLabel;
        var readsRun = view.Tenant || run.Tenant ||
                       (press is not null && press != PressLabel.System &&
                        (view.Presses.Contains(press) || run.Presses.Contains(press)));
        var readsWorkflow = definitionLabel is null ? view.Tenant : view.CanRead(definitionLabel, shippedDefault);
        return readsRun && readsWorkflow;
    }
}
