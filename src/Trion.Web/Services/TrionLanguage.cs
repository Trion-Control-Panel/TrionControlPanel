using System.Globalization;
using System.Reflection;
using Trion.Core.Plugins;
using Trion.Plugins.Sdk.Localization;

namespace Trion.Web.Services;

/// <summary>
/// Trion's languages for modules (the SDK's <see cref="ITrionLanguage"/>). The language of the person looking
/// is the request's culture (request localization: the <c>trion_lang</c> cookie, else the browser's), which
/// also flows into the Blazor circuit.
/// </summary>
public sealed class TrionLanguage : ITrionLanguage
{
    /// <summary>The cultures Trion offers, English first. Program.cs configures request localization from it.</summary>
    public static readonly string[] All = ["en", "de", "ro"];

    public IReadOnlyList<string> Supported => All;

    public string Current
    {
        get
        {
            var two = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            return Array.IndexOf(All, two) >= 0 ? two : "en";
        }
    }
}

/// <summary>
/// What the host itself shows of a module, in the viewer's language: its name and description, and the titles it
/// registered (side panel, Settings pages and their captions, buttons, notification topics, setup dialogs).
/// Modules write those in English; the translation is looked up in the module's own files (<see cref="PluginTexts"/>).
/// </summary>
public sealed class PluginLabels(PluginNavRegistry registry, ITrionLanguage language)
{
    /// <summary><paramref name="text"/> of a registration (the object the registry handed out).</summary>
    public string Of(object registration, string? text) => Of(registry.AssemblyOf(registration), text);

    /// <summary><paramref name="text"/> of the module that <paramref name="assembly"/> is.</summary>
    public string Of(Assembly? assembly, string? text) =>
        string.IsNullOrEmpty(text) || assembly is null ? text ?? "" : PluginTexts.For(assembly).Get(language.Current, text);
}
