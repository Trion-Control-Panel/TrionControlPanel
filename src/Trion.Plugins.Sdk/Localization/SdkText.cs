using System.Globalization;

namespace Trion.Plugins.Sdk.Localization;

/// <summary>
/// The SDK's own texts (state words, "3 days ago", the shared components' few lines) in Trion's language. They are
/// kept like a module's: English in the code, <c>Localization/de.json</c> and <c>ro.json</c> embedded in the SDK.
/// Static helpers have no service to ask, so the language is the one of <see cref="CultureInfo.CurrentUICulture"/>,
/// which the host sets for every request and circuit to the same value as <see cref="ITrionLanguage.Current"/>.
/// A language the SDK has no file for is shown in English. SDK 2.8.
/// </summary>
internal static class SdkText
{
    private static readonly PluginTexts Texts = PluginTexts.For(typeof(SdkText).Assembly);

    // The languages there is a file for, read once from the embedded "....Localization.<language>.json" names
    private static readonly HashSet<string> Translated = new(
        typeof(SdkText).Assembly.GetManifestResourceNames()
            .Where(n => n.Contains(".Localization.", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Split('.')[^2]),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Two letters: the language of the person looking at the page, or "en" when the SDK has no texts for it.</summary>
    public static string Language
    {
        get
        {
            var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return Translated.Contains(language) ? language.ToLowerInvariant() : "en";
        }
    }

    /// <summary>
    /// The culture month names are taken from, so a date is in the same language as the words around it. English
    /// keeps the invariant culture ("4 Mar 2026"), as before the SDK had languages.
    /// </summary>
    public static CultureInfo Culture
    {
        get
        {
            var language = Language;
            if (language == "en") return CultureInfo.InvariantCulture;
            try { return CultureInfo.GetCultureInfo(language); }
            catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }   // a system without culture data
        }
    }

    /// <summary><paramref name="english"/> in the current language, with <paramref name="args"/> filled in.</summary>
    public static string T(string english, params object?[] args) => Texts.Get(Language, english, args);

    /// <summary><paramref name="english"/> in <paramref name="language"/> (for lists built once per language).</summary>
    public static string In(string language, string english) => Texts.Get(language, english);
}
