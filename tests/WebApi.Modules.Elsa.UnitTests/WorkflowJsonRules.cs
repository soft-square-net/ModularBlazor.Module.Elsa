using soft.square.net.Module.Elsa;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>The workflow preview: where it reads a definition from and what its saved pictures are called.</summary>
public class WorkflowJsonRules
{
    [Fact]
    public void A_definition_is_read_from_Elsas_own_api_at_its_latest_version()
    {
        WorkflowJson.Address("a1b2").ShouldBe("api/elsa/elsa/api/workflow-definitions/by-definition-id/a1b2?versionOptions=Latest");
    }

    [Fact]
    public void An_id_is_escaped_so_it_cannot_change_the_address()
    {
        var address = WorkflowJson.Address("x/../y?z=1");
        address.ShouldStartWith("api/elsa/elsa/api/workflow-definitions/by-definition-id/");
        address.ShouldNotContain("../");
        address.Split('?').Length.ShouldBe(2);
    }

    [Theory]
    [InlineData("Approve post", "approve-post")]
    [InlineData("  News / Desk  ", "news-desk")]
    [InlineData("اعتماد الخبر", "اعتماد-الخبر")]
    [InlineData("???", "workflow")]
    public void A_saved_picture_is_named_after_the_workflow(string name, string expected) =>
        WorkflowJson.FileName(name).ShouldBe(expected);
}
