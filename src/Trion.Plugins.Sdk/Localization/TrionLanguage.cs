using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace Trion.Plugins.Sdk.Localization;

/// <summary>
/// Trion's languages, asked of the host: a module never decides the language itself. <see cref="Current"/> is the
/// language of the person looking at the page right now ("en", "de", "ro"). SDK 2.8.
/// </summary>
public interface ITrionLanguage
{
    /// <summary>Two letters, one of <see cref="Supported"/>.</summary>
    string Current { get; }

    /// <summary>Every language Trion offers, English first. A module carries a translation for each.</summary>
    IReadOnlyList<string> Supported { get; }
}

/// <summary>
/// A module's own translations. The English text is the key: a module writes its texts in English
/// (<c>@T("Restart web server")</c>) and ships one file per other language as an embedded resource named
/// <c>Localization/&lt;language&gt;.json</c> ({"Restart web server": "Webserver neu starten", ...}). A text
/// without a translation is shown in English, so a missing line never breaks a page. Placeholders are
/// <c>{0}</c>, <c>{1}</c> (string.Format). SDK 2.8.
/// </summary>
public sealed class PluginTexts
{
    private static readonly ConcurrentDictionary<Assembly, PluginTexts> ByAssembly = new();

    private readonly Assembly _assembly;
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _languages = new(StringComparer.OrdinalIgnoreCase);

    private PluginTexts(Assembly assembly) => _assembly = assembly;

    /// <summary>The texts of the module that <paramref name="assembly"/> is.</summary>
    public static PluginTexts For(Assembly assembly) => ByAssembly.GetOrAdd(assembly, a => new PluginTexts(a));

    /// <summary>Forgets a module's texts (the host calls it when the module is unloaded or replaced).</summary>
    public static void Forget(Assembly assembly) => ByAssembly.TryRemove(assembly, out _);

    /// <summary><paramref name="english"/> in <paramref name="language"/>, with <paramref name="args"/> filled in.</summary>
    public string Get(string language, string english, params object?[] args)
    {
        var text = language is "en" or "" ? english
                 : Language(language).TryGetValue(english, out var translated) && translated.Length > 0 ? translated : english;
        if (args.Length == 0) return text;
        try { return string.Format(CultureInfo.CurrentCulture, text, args); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, english, args); }   // a translation with a broken placeholder
    }

    private IReadOnlyDictionary<string, string> Language(string language) => _languages.GetOrAdd(language, lang =>
    {
        // "<RootNamespace>.Localization.de.json"
        var name = _assembly.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith($".Localization.{lang}.json", StringComparison.OrdinalIgnoreCase));
        if (name is null) return new Dictionary<string, string>();
        try
        {
            using var stream = _assembly.GetManifestResourceStream(name)!;
            return JsonSerializer.Deserialize<Dictionary<string, string>>(stream,
                       new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                   ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();   // a broken file: English, not a broken page
        }
    });
}
