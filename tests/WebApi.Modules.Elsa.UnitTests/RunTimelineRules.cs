using System.Net;
using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Press;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Runs;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Shipped;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>What the run timeline shows to everyone who may see the record, and who it offers the diagram to.</summary>
public class RunTimelineRules
{
    private static readonly ShippedWorkflowCatalog Shipped = new(new ConfigurationBuilder().Build());

    [Theory]
    [InlineData("SoftSquare.Newsroom.RunFilePost", "file")]
    [InlineData("SoftSquare.Newsroom.AskToHandIn", "handIn")]
    [InlineData("SoftSquare.Newsroom.AskToReview", "review")]
    [InlineData("Elsa.Start", "start")]
    [InlineData("SoftSquare.Newsroom.AskToReview", "AskToReview1")]
    [InlineData("SoftSquare.Newsroom.AskToReview", "AskToReview")]
    [InlineData("Platform.AskUser", "AskUser12")]
    [InlineData("Elsa.FlowDecision", "flowDecision2")]
    [InlineData("Elsa.Delay", "")]
    [InlineData("Elsa.Delay", "   ")]
    [InlineData("Elsa.Delay", null)]
    public void An_internal_step_name_is_not_shown(string type, string? name) =>
        RunStepNames.Of(Shipped).Shown(type, name).ShouldBeNull();

    [Theory]
    [InlineData("SoftSquare.Newsroom.AskToReview", "Legal review")]
    [InlineData("SoftSquare.Newsroom.AskToReview", "المراجعة القانونية")]
    [InlineData("SoftSquare.Newsroom.AskToReview", "AskToReview for legal")]
    [InlineData("Platform.AskUser", "Editor decides")]
    // A shipped name is internal for the kind of step that has it, not for any other.
    [InlineData("Elsa.WriteLine", "file")]
    public void A_name_an_author_chose_is_shown(string type, string name) =>
        RunStepNames.Of(Shipped).Shown(type, name).ShouldBe(name);

    private static PressAccess Grants(string view = "", string run = "", string design = "")
    {
        static PressScope Of(string scopes) => PressScope.From(scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return new PressAccess(Of(view), Of(design), Of(run));
    }

    [Theory]
    // Without the filter the view and run rights alone are not enough: see the next test.
    [InlineData(false, "tenant", "tenant", "a", "a", false, false)]
    [InlineData(false, "press:a", "press:a", "a", "a", false, false)]
    // With it, a press's right reaches its press's run of its own or a shipped workflow...
    [InlineData(true, "press:a", "", "a", "a", false, true)]
    [InlineData(true, "press:a", "", "a", "system", true, true)]
    // ... but not the diagram of a tenant-made system workflow, which it may not read ...
    [InlineData(true, "press:a", "press:a", "a", "system", false, false)]
    // ... nor another press's run or workflow, nor a system run without a press.
    [InlineData(true, "press:b", "press:b", "a", "system", true, false)]
    [InlineData(true, "press:a", "press:a", "b", "a", false, false)]
    [InlineData(true, "press:a", "press:a", null, "system", true, false)]
    // A run right alone cannot read the workflow.
    [InlineData(true, "", "press:a", "a", "a", false, false)]
    [InlineData(true, "", "tenant", "a", "a", false, false)]
    [InlineData(true, "tenant", "", null, "system", false, true)]
    [InlineData(true, "tenant", "", "a", null, false, true)]
    [InlineData(true, "press:a", "", "a", null, false, false)]
    public void The_diagram_is_offered_where_the_viewers_calls_are_allowed(bool filter, string view, string run,
        string? runPress, string? label, bool shipped, bool expected) =>
        RunViewerRights.MayDraw(new RunViewer(Grants(view, run), filter), runPress, label, shipped).ShouldBe(expected);

    // The viewer's calls need view, run and design, each for the whole tenant.
    [Theory]
    [InlineData("tenant", "tenant", "tenant", true)]
    [InlineData("tenant", "tenant", "", false)]
    [InlineData("tenant", "tenant", "press:a", false)]
    [InlineData("tenant", "", "tenant", false)]
    [InlineData("", "tenant", "tenant", false)]
    [InlineData("press:a", "tenant", "tenant", false)]
    [InlineData("tenant", "press:a", "tenant", false)]
    public void Without_the_press_filter_the_diagram_takes_all_three_rights_for_the_tenant(string view, string run,
        string design, bool expected) =>
        RunViewerRights.MayDraw(new RunViewer(Grants(view, run, design), false), "a", "a", false).ShouldBe(expected);

    [Fact]
    public void A_design_right_alone_offers_no_diagram()
    {
        foreach (var filter in new[] { false, true })
            RunViewerRights.MayDraw(new RunViewer(Grants(design: "tenant press:a"), filter), "a", "a", false)
                .ShouldBeFalse();
    }

    // Whether Studio is served

    private sealed class Gateway(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(answer());
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static IConfiguration At(string gateway) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Elsa:PlatformApiBaseUrl"] = gateway }).Build();

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"Backend":{"Url":"/api/elsa/elsa/api"}}""", true)]
    [InlineData(HttpStatusCode.OK, "<html>some other app</html>", false)]
    [InlineData(HttpStatusCode.OK, "{}", false)]
    [InlineData(HttpStatusCode.OK, "[]", false)]
    [InlineData(HttpStatusCode.NotFound, "", false)]
    [InlineData(HttpStatusCode.BadGateway, "", false)]
    public async Task Studio_is_served_only_when_the_gateway_gives_its_settings(HttpStatusCode status, string body,
        bool served)
    {
        var gateway = new Gateway(() => new HttpResponseMessage(status) { Content = new StringContent(body) });
        using var studio = new GatewayElsaStudio(At("http://gateway:1/"), new Clock(), gateway);

        (await studio.IsServedAsync(TestContext.Current.CancellationToken)).ShouldBe(served);
        gateway.Asked.ShouldBe(["http://gateway:1/studio/elsa/appsettings.json"]);
    }

    [Fact]
    public async Task No_answer_means_not_served_and_an_answer_is_kept_for_a_minute()
    {
        var down = true;
        var gateway = new Gateway(() => down
            ? throw new HttpRequestException("refused")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"Backend":{}}""") });
        var clock = new Clock();
        using var studio = new GatewayElsaStudio(At("http://gateway:1"), clock, gateway);
        var ct = TestContext.Current.CancellationToken;

        (await studio.IsServedAsync(ct)).ShouldBeFalse();
        down = false;
        clock.Now += TimeSpan.FromSeconds(59);
        (await studio.IsServedAsync(ct)).ShouldBeFalse();
        clock.Now += TimeSpan.FromSeconds(2);
        (await studio.IsServedAsync(ct)).ShouldBeTrue();
        gateway.Asked.Count.ShouldBe(2);
    }
}
