namespace soft.square.net.ElsaStudio.Host.Tests;

/// <summary>Who writes a workflow is told that its step names are read by everyone who may see a post.</summary>
public sealed class AuthorWarning
{
    [Theory]
    [InlineData("workflows/definitions")]
    [InlineData("workflows/definitions?tenant=acme")]
    [InlineData("workflows/definitions/news-story/edit")]
    public void The_definition_pages_warn_in_both_languages(string path)
    {
        AuthorNotice.For(path, arabic: false)!.Value.Text.ShouldContain("Everyone who may see a post");
        AuthorNotice.For(path, arabic: true)!.Value.Text.ShouldContain("كل من يستطيع رؤية منشور");
    }

    [Theory]
    [InlineData("")]
    [InlineData("workflows/instances")]
    [InlineData("workflows/instances/run-1/view?tenant=acme&viewer=1")]
    [InlineData("workflows/definitions-other")]
    [InlineData("authentication/login-callback")]
    public void Other_pages_do_not(string path) => AuthorNotice.For(path, arabic: false).ShouldBeNull();
}
