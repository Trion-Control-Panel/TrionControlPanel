using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Tests;

internal sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _data = [];

    public string? GetSecret(string key)            => _data.GetValueOrDefault(key);
    public void SetSecret(string key, string value) => _data[key] = value;
    public void DeleteSecret(string key)            => _data.Remove(key);
}
