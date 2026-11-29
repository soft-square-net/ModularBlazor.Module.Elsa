using System.Globalization;
using System.Text.RegularExpressions;
using Elsa.Studio.Localization;
using Microsoft.Extensions.DependencyInjection;
using soft.square.net.ElsaStudio.Host.Localization;

namespace soft.square.net.ElsaStudio.Host.Tests;

/// <summary>Studio in Arabic: the catalog is complete for the packages in use, and English stays as it was.</summary>
public sealed partial class ArabicStudio
{
    private static readonly ArabicLocalizationProvider Provider = new();

    [Fact]
    public void Every_text_the_packages_ask_for_has_an_Arabic_one()
    {
        var texts = StudioTexts.Read();

        texts.Count.ShouldBeGreaterThan(600, "the packages' texts were not read");
        texts.Where(text => !ArabicLocalizationProvider.Catalog.ContainsKey(text)).ShouldBeEmpty();
    }

    [Fact]
    public void The_catalog_has_no_text_the_packages_no_longer_ask_for()
    {
        var texts = StudioTexts.Read();

        ArabicLocalizationProvider.Catalog.Keys.Where(key => !texts.Contains(key)).ShouldBeEmpty();
    }

    [Fact]
    public void A_translation_has_text_and_the_same_placeholders()
    {
        foreach (var (english, arabic) in ArabicLocalizationProvider.Catalog)
        {
            arabic.ShouldNotBeNullOrEmpty(english);
            Placeholders(arabic).ShouldBe(Placeholders(english), english);
        }

        static string[] Placeholders(string text) => Placeholder().Matches(text).Select(m => m.Value).Order().ToArray();
    }

    [Fact]
    public void Studios_singleton_localizer_gets_the_Arabic_texts()
    {
        var services = new ServiceCollection().AddSingleton<ILocalizer, DefaultLocalizer>().AddArabicTexts();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        In("ar", () => provider.GetRequiredService<ILocalizer>()["Save"].Value).ShouldBe("حفظ");
    }

    [Theory]
    [InlineData("ar", "حفظ")]
    [InlineData("ar-EG", "حفظ")]
    [InlineData("en-US", "Save")]
    [InlineData("fr-FR", "Save")]
    public void The_text_follows_the_language(string culture, string expected) =>
        In(culture, () => Provider.GetTranslation("Save")).ShouldBe(expected);

    [Fact]
    public void English_is_exactly_what_Studio_asks_for() => In("en-US", () =>
    {
        foreach (var text in ArabicLocalizationProvider.Catalog.Keys) Provider.GetTranslation(text).ShouldBe(text);
        return true;
    });

    [Fact]
    public void A_text_without_a_translation_stays_as_it_is() =>
        In("ar", () => Provider.GetTranslation("Write Line")).ShouldBe("Write Line");

    [Theory]
    [InlineData("ar")]
    [InlineData("ar-SA")]
    [InlineData("AR-eg")]
    public void The_platforms_Arabic_is_right_to_left_with_Gregorian_dates(string asked)
    {
        var culture = PlatformLanguage.Of(asked).ShouldNotBeNull();

        culture.Name.ShouldBe("ar");
        culture.TextInfo.IsRightToLeft.ShouldBeTrue();
        culture.DateTimeFormat.Calendar.ShouldBeOfType<GregorianCalendar>();
        new DateTime(2026, 11, 29).ToString("D", culture).ShouldContain("2026");
    }

    [Theory]
    [InlineData("en", "en-US")]
    [InlineData("en-GB", "en-US")]
    [InlineData("fr", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Another_language_is_English_or_Studios_saved_culture(string? asked, string? expected) =>
        PlatformLanguage.Of(asked)?.Name.ShouldBe(expected);

    private static T In<T>(string culture, Func<T> read)
    {
        var before = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try { return read(); }
        finally { CultureInfo.CurrentUICulture = before; }
    }

    [GeneratedRegex(@"\{\d+[^}]*\}")]
    private static partial Regex Placeholder();
}
