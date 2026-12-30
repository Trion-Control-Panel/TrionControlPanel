using Trion.Core.Plugins;
using Xunit;

namespace Trion.Core.Tests.Plugins;

/// <summary>What modules need of each other (ITrionPlugin.Requires): the order they load in, and which do not load.</summary>
public sealed class PluginDependenciesTests
{
    private static PluginDependencies.Module M(string slug, params string[] requires) => new(slug, slug, requires);

    [Fact]
    public void A_required_module_comes_before_the_ones_that_need_it()
    {
        var r = PluginDependencies.Resolve([M("game-website", "web-server", "database-access"), M("web-server"), M("database-access")]);
        Assert.Empty(r.Missing);
        Assert.Equal(["web-server", "database-access", "game-website"], r.Order);
    }

    [Fact]
    public void Modules_that_need_nothing_keep_their_order()
    {
        var r = PluginDependencies.Resolve([M("b"), M("a"), M("c")]);
        Assert.Equal(["b", "a", "c"], r.Order);
    }

    [Fact]
    public void A_module_does_not_load_while_one_it_needs_is_missing()
    {
        var r = PluginDependencies.Resolve([M("game-website", "database-access"), M("dashboard")]);
        Assert.Equal(["dashboard"], r.Order);
        Assert.Equal(["database-access"], r.Missing["game-website"]);
    }

    [Fact]
    public void A_module_that_needs_one_that_cannot_load_does_not_load_either()
    {
        // c needs b, b needs a, a is not there
        var r = PluginDependencies.Resolve([M("c", "b"), M("b", "a"), M("d")]);
        Assert.Equal(["d"], r.Order);
        Assert.Equal(["a"], r.Missing["b"]);
        Assert.Equal(["b"], r.Missing["c"]);
    }

    [Fact]
    public void Two_modules_that_need_each_other_both_load_and_it_ends()
    {
        var r = PluginDependencies.Resolve([M("a", "b"), M("b", "a")]);
        Assert.Empty(r.Missing);
        Assert.Equal(2, r.Order.Count);
        Assert.Contains("a", r.Order);
        Assert.Contains("b", r.Order);
    }

    [Fact]
    public void Slugs_are_compared_without_case_and_a_module_may_name_itself()
    {
        var r = PluginDependencies.Resolve([M("a", "A", "B", "", "b"), M("b")]);
        Assert.Empty(r.Missing);
        Assert.Equal(["b", "a"], r.Order);
    }

    [Fact]
    public void A_module_without_a_slug_cannot_be_required_but_loads()
    {
        var r = PluginDependencies.Resolve([new("file1", "", []), new("file2", "x", [""])]);
        Assert.Empty(r.Missing);
        Assert.Equal(["file1", "file2"], r.Order);
    }
}
