namespace Trion.Core.Plugins;

/// <summary>
/// What modules need of each other (<c>ITrionPlugin.Requires</c>, SDK 2.8): which of them can load, and in which
/// order, so that a module comes after the ones it requires. Used by <see cref="PluginLoader"/>.
/// </summary>
public static class PluginDependencies
{
    /// <param name="Key">Whatever tells the caller's modules apart.</param>
    /// <param name="Slug">The module's store slug; empty when it names none (nothing can require it then).</param>
    public sealed record Module(string Key, string Slug, IReadOnlyList<string> Requires);

    /// <param name="Order">The keys of the modules that can load, a required module before the ones that need it.</param>
    /// <param name="Missing">
    /// The modules that cannot load, each with the slugs it waits for: modules that are not there, or that cannot
    /// load themselves.
    /// </param>
    public sealed record Result(IReadOnlyList<string> Order, IReadOnlyDictionary<string, IReadOnlyList<string>> Missing);

    public static Result Resolve(IReadOnlyList<Module> modules)
    {
        // Take out every module that waits for one that is not there, until nothing changes: a module that
        // needs one that was taken out goes too. Two modules that need each other both stay.
        var loadable = modules.ToList();
        var missing  = new Dictionary<string, IReadOnlyList<string>>();
        for (var changed = true; changed;)
        {
            changed = false;
            var slugs = Slugs(loadable);
            foreach (var m in loadable.ToList())
            {
                var lacks = Needs(m).Where(r => !slugs.Contains(r)).ToList();
                if (lacks.Count == 0) continue;
                missing[m.Key] = lacks;
                loadable.Remove(m);
                changed = true;
            }
        }

        // Required first; otherwise the order they came in. A circle is entered once and then left alone.
        var bySlug = new Dictionary<string, Module>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in loadable)
            if (m.Slug.Length > 0) bySlug.TryAdd(m.Slug, m);
        var order = new List<string>();
        var seen  = new HashSet<Module>();
        void Visit(Module m)
        {
            if (!seen.Add(m)) return;
            foreach (var r in Needs(m))
                if (bySlug.TryGetValue(r, out var required)) Visit(required);
            order.Add(m.Key);
        }
        foreach (var m in loadable) Visit(m);
        return new Result(order, missing);
    }

    // The slugs a module requires, without empty ones, doubles and itself
    private static IEnumerable<string> Needs(Module m) =>
        m.Requires.Where(r => !string.IsNullOrWhiteSpace(r) && !r.Equals(m.Slug, StringComparison.OrdinalIgnoreCase))
                  .Distinct(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> Slugs(IEnumerable<Module> modules) =>
        modules.Where(m => m.Slug.Length > 0).Select(m => m.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
