using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

public class ElsaViewerGateRules
{
    private const string Run = "elsa/api/workflow-instances/{id}";
    private const string Definitions = "elsa/api/workflow-definitions";

    [Theory]
    [InlineData("client_id", "elsa-viewer")]
    [InlineData("aud", "modular-elsa-viewer")]
    public async Task AViewersTokenReadsARunAndNothingElse(string claim, string value)
    {
        (await StatusAsync(claim, value, "GET", Run)).ShouldBe(200);
        (await StatusAsync(claim, value, "DELETE", Run)).ShouldBe(403);
        (await StatusAsync(claim, value, "GET", Definitions)).ShouldBe(403);
        (await StatusAsync(claim, value, "POST", Definitions)).ShouldBe(403);
        (await StatusAsync(claim, value, "GET", pattern: null)).ShouldBe(403);
    }

    [Fact]
    public async Task OtherTokensPassThroughToThePermissionCheck()
    {
        (await StatusAsync("client_id", "elsa-studio", "POST", Definitions)).ShouldBe(200);
        (await StatusAsync("aud", "modular-api", "DELETE", Run)).ShouldBe(200);
    }

    private static async Task<int> StatusAsync(string claim, string value, string method, string? pattern)
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claim, value)], "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
        context.Request.Method = method;
        context.Response.Body = new MemoryStream();
        if (pattern is not null)
            context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(pattern), 0,
                EndpointMetadataCollection.Empty, pattern));
        await new ElsaViewerGate(_ => Task.CompletedTask).InvokeAsync(context);
        return context.Response.StatusCode;
    }
}
