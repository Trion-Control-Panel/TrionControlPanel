using System.Text.RegularExpressions;
using Trion.Core.Abstractions.Settings;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Web.Services;

/// <summary>
/// SDK <see cref="IPluginSecrets"/>: module secrets live in the platform's secret store as "module_&lt;key&gt;", so a
/// module can neither read nor overwrite a secret of Trion itself (the agent key, the MySQL admin password).
/// </summary>
public sealed partial class PluginSecretsAdapter(ISecretStore secrets) : IPluginSecrets
{
    public string? Get(string key) => secrets.GetSecret(Name(key));

    public void Set(string key, string? value)
    {
        if (string.IsNullOrEmpty(value)) secrets.DeleteSecret(Name(key));
        else secrets.SetSecret(Name(key), value);
    }

    private static string Name(string key) =>
        key is not null && SafeKey().IsMatch(key)
            ? "module_" + key
            : throw new ArgumentException("A secret's key is lower-case letters, digits and '_', 60 at most.", nameof(key));

    [GeneratedRegex("^[a-z0-9_]{1,60}$")]
    private static partial Regex SafeKey();
}
