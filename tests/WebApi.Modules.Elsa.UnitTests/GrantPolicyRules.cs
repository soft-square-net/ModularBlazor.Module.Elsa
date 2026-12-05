using Microsoft.Extensions.Configuration;
using soft.square.net.WebApi.Contracts.Security;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Grants;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

public sealed class GrantPolicyRules
{
    private static GrantPolicy With(string? listed) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [GrantPolicy.Setting] = listed }).Build());

    private static readonly IReadOnlyList<ModulePermissionSet> Catalog =
    [
        new("content", "Content",
        [
            new("content.richtext.basic"), new("content.richtext.full"), new("content.review"),
            new("content.secrets") { BlockedWhileActing = true }
        ])
    ];

    [Fact]
    public void Only_the_rich_text_rights_unless_the_setting_says_otherwise()
    {
        var policy = With(null);

        policy.Refusal("content.richtext.basic", Catalog).ShouldBeNull();
        policy.Refusal("content.richtext.full", Catalog).ShouldBeNull();
        policy.Refusal("content.review", Catalog).ShouldNotBeNull();
        With("content.review").Refusal("content.review", Catalog).ShouldBeNull();
        With("").Refusal("content.richtext.full", Catalog).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("access.grants.manage")]
    [InlineData("platform.modules.manage")]
    [InlineData("platform.impersonate")]
    [InlineData("workflow.design")]
    [InlineData("workflow.run")]
    [InlineData("impersonation.start")]
    [InlineData("content.*")]
    public void Some_are_never_granted_whatever_the_setting_lists(string permission) =>
        With(permission).Refusal(permission).ShouldNotBeNull();

    [Fact]
    public void Nor_one_blocked_while_acting_or_unknown_to_the_installation()
    {
        With("content.secrets").Refusal("content.secrets", Catalog).ShouldNotBeNull();
        With("content.nothing").Refusal("content.nothing", Catalog).ShouldNotBeNull();
        With("content.richtext.full").Refusal("content.richtext.full", null).ShouldNotBeNull();
    }
}
