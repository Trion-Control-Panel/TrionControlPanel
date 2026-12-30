using System.Reflection;

namespace Trion.Core.Plugins;

public sealed record PluginManifest
{
    public required string   Name         { get; init; }
    public required string   Version      { get; init; }
    public required string   Description  { get; init; }
    public required string   Author       { get; init; }
    public required string   AssemblyPath { get; init; }
    public required Assembly Assembly     { get; init; }
    public required string   Hash         { get; init; }
    public          bool     IsApproved   { get; init; }
    /// <summary>Has a valid store signature (.sig): it loads without being on the approval list.</summary>
    public          bool     IsSigned     { get; init; }
    public          string?  LoadError    { get; init; }
    /// <summary>The module's store slug (ITrionPlugin.Slug, SDK 2.8); empty when it names none or could not be read.</summary>
    public          string   Slug         { get; init; } = "";
    /// <summary>The slugs of the modules it needs (ITrionPlugin.Requires).</summary>
    public          IReadOnlyList<string> Requires   { get; init; } = [];
    /// <summary>Not loaded because these modules it needs are missing or not loaded (slugs); empty otherwise.</summary>
    public          IReadOnlyList<string> WaitingFor { get; init; } = [];
}
