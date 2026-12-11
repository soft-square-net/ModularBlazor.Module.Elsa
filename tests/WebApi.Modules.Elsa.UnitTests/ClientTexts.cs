using System.Text.Json;
using System.Text.RegularExpressions;

namespace soft.square.net.WebApi.Modules.Elsa.UnitTests;

/// <summary>The client module's texts: every English text a page shows has an Arabic one.</summary>
public partial class ClientTexts
{
    [GeneratedRegex("""L\["((?:[^"\\]|\\.)*)"[,\]]""")]
    private static partial Regex Literal();

    [GeneratedRegex("""=> "((?:[^"\\]|\\.)*)"(?=,|;|\s*$)""", RegexOptions.Multiline)]
    private static partial Regex Mapped();

    private static string Client()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var client = Path.Combine(dir.FullName, "src", "Module.Elsa");
            if (Directory.Exists(client)) return client;
        }

        throw new DirectoryNotFoundException("src/Module.Elsa was not found above the test's folder.");
    }

    [Fact]
    public void Every_text_of_the_pages_has_an_arabic_one()
    {
        var client = Client();
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(client, "i18n", "ar.json")));
        var arabic = json.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        var wanted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var page in Directory.GetFiles(Path.Combine(client, "Pages"), "*.razor"))
            foreach (Match m in Literal().Matches(File.ReadAllText(page))) wanted.Add(m.Groups[1].Value);
        foreach (var code in new[] { "ProblemTexts.cs", "ElsaModels.cs" })
            foreach (Match m in Mapped().Matches(File.ReadAllText(Path.Combine(client, code))))
                if (m.Groups[1].Value != "not known" || code == "ElsaModels.cs") wanted.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(File.ReadAllText(Path.Combine(client, "ModuleInfo.cs")), """MenuLink\("[^"]+", "([^"]+)"""))
            wanted.Add(m.Groups[1].Value);

        wanted.Count.ShouldBeGreaterThan(40); // the scan found the pages' texts
        wanted.Where(text => !arabic.Contains(text)).ShouldBeEmpty();
    }
}
