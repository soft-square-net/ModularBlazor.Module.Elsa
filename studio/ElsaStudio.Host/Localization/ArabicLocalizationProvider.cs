using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Elsa.Studio.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace soft.square.net.ElsaStudio.Host.Localization;

/// <summary>
/// Studio's texts in Arabic. Elsa Studio's packages carry no translation: their pages ask
/// <see cref="ILocalizationProvider"/> for each text, using the English text as the key, and this gives the Arabic one.
/// In every other language, and for a text <c>ar.json</c> does not have, the answer is the key itself, which is what
/// Elsa Studio's own provider answers.
/// </summary>
public sealed class ArabicLocalizationProvider : ILocalizationProvider
{
    /// <summary>The Arabic catalog, English text to Arabic.</summary>
    public static FrozenDictionary<string, string> Catalog { get; } = Load();

    public string GetTranslation(string key) =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" && Catalog.TryGetValue(key, out var text) ? text : key;

    private static FrozenDictionary<string, string> Load()
    {
        var assembly = typeof(ArabicLocalizationProvider).Assembly;
        using var stream = assembly.GetManifestResourceStream("i18n.ar.json")
            ?? throw new InvalidOperationException("The Arabic catalog is not embedded in the Studio host.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Registers Studio's Arabic texts.</summary>
public static class ArabicTexts
{
    /// <summary>
    /// Replaces Elsa Studio's provider, which answers every text with itself. A singleton: Elsa Studio's localizer is one.
    /// </summary>
    public static IServiceCollection AddArabicTexts(this IServiceCollection services) =>
        services.Replace(ServiceDescriptor.Singleton<ILocalizationProvider, ArabicLocalizationProvider>());
}
