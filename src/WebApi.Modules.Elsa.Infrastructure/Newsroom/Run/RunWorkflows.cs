using Elsa.Workflows.Models;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>The default run workflows, which ship as files (<c>Shipped/Workflows</c>).</summary>
public static class RunWorkflows
{
    public const string Post = "newsroom-run-post";
    public const string Content = "newsroom-run-content";

    /// <summary>
    /// A run workflow is one with at least one <see cref="RunActivity"/>: the engine starts it bound to a post, and in it
    /// no activity runs that takes a post or a content as an input.
    /// </summary>
    public static bool IsRunWorkflow(WorkflowGraph graph) =>
        graph.Nodes.Any(n => n.Activity is RunActivity);
}

/// <summary>A workflow was not started for a post: its press or its activities do not allow it.</summary>
public sealed class RunRefusedException(string message) : InvalidOperationException(message);

/// <summary>The post a run is to be started for.</summary>
/// <param name="EndsAt">When the whole post is due; no task is due later.</param>
public sealed record RunSubject(Guid ProjectId, int PostId, Guid SectionId, DateTimeOffset? EndsAt = null);
