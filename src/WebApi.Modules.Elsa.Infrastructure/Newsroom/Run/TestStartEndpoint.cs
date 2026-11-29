using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Platform;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Runtime;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

internal sealed record TestStartRequest(
    Guid ProjectId, int PostId, Guid SectionId, string? DefinitionId = null, DateTimeOffset? EndsAt = null);

/// <summary>
/// <c>POST /api/elsa/newsroom/test-start</c>: starts a post run's workflow for an approved project, for trying one out
/// before NewsRoom chooses and starts them. Off unless <see cref="Setting"/> is on. A POST, so the module's permission
/// check asks for <c>workflow.design</c> for the whole tenant. The post's press comes from Content, and what the run
/// may do is what any run may.
/// </summary>
internal static class TestStartEndpoint
{
    public const string Setting = "Elsa:Newsroom:TestStart";

    public static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/newsroom/test-start", async (HttpContext http) =>
        {
            if (!http.RequestServices.GetRequiredService<IConfiguration>().GetValue(Setting, false))
                return Results.NotFound();

            TestStartRequest? request;
            try { request = await http.Request.ReadFromJsonAsync<TestStartRequest>(http.RequestAborted); }
            catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException) { request = null; }
            if (request is not { PostId: > 0 } || request.ProjectId == Guid.Empty || request.SectionId == Guid.Empty)
                return Results.Problem("Give a projectId, postId and sectionId.", statusCode: StatusCodes.Status400BadRequest);

            try
            {
                var definition = request.DefinitionId is { Length: > 0 } given ? given : RunWorkflows.Post;
                var id = await http.RequestServices.GetRequiredService<NewsroomWorkflows>().StartRunAsync(
                    new RunSubject(request.ProjectId, request.PostId, request.SectionId, request.EndsAt), definition,
                    http.RequestAborted);
                return id is null
                    ? Results.Problem("The project already has a workflow, or is over.", statusCode: StatusCodes.Status409Conflict)
                    : Results.Ok(new { instanceId = id, definitionId = definition });
            }
            catch (RunRefusedException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status409Conflict);
            }
            catch (PlatformUnavailableException exception)
            {
                return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
}
