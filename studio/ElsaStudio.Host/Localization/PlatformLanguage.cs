using System.Globalization;

namespace soft.square.net.ElsaStudio.Host.Localization;

/// <summary>
/// The platform's language as Studio applies it. <c>language.js</c> reads what the platform says (the frame address's
/// <c>?culture=</c>, or the platform client's saved choice on the same origin) before the app starts.
/// <para>
/// Arabic is the culture <c>ar</c>, the one the platform's client uses: its calendar is Gregorian. <c>ar-SA</c> would
/// show Hijri dates.
/// </para>
/// </summary>
public static class PlatformLanguage
{
    public const string Arabic = "ar";
    public const string English = "en-US";

    /// <summary>The culture Studio uses for a language the platform names; null for one Studio does not offer.</summary>
    public static CultureInfo? Of(string? asked) => asked?.Split('-')[0].Trim().ToLowerInvariant() switch
    {
        "ar" => CultureInfo.GetCultureInfo(Arabic),
        "en" => CultureInfo.GetCultureInfo(English),
        _ => null
    };

    public static void Apply(CultureInfo culture)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;
    }
}
