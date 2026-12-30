using System.Text.Json;
using Trion.Core.Plugins;
using Xunit;

namespace Trion.Core.Tests.Plugins;

public sealed class PluginInstallerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "trion-plugins-" + Guid.NewGuid().ToString("N"));

    public PluginInstallerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    // Install/Uninstall bookkeeping never touches Phoenix, so no identity service is needed.
    private PluginInstaller CreateSut(params string[] loadedFiles) =>
        new(_dir, null!, isLoaded: path => loadedFiles.Any(f =>
            string.Equals(Path.Combine(_dir, f), path, StringComparison.OrdinalIgnoreCase)));

    private void PutModule(string slug, string version)
    {
        File.WriteAllText(Path.Combine(_dir, slug + ".dll"), "dll");
        File.WriteAllText(Path.Combine(_dir, slug + ".dll.sig"), "sig");
        var receipts = new[] { new InstalledModule(slug, version, slug + ".dll", "00", DateTimeOffset.UtcNow) };
        File.WriteAllText(Path.Combine(_dir, "installed-modules.json"), JsonSerializer.Serialize(receipts));
    }

    [Fact]
    public void Status_ReportsReceiptVersion()
    {
        PutModule("server-control", "1.2.0");
        var status = CreateSut().GetStatuses()["server-control"];
        Assert.Equal(ModuleInstallState.Installed, status.State);
        Assert.Equal("1.2.0", status.InstalledVersion);
    }

    [Fact]
    public void LegacyDll_WithSig_IsInstalledWithUnknownVersion_WithoutSig_IsIgnored()
    {
        File.WriteAllText(Path.Combine(_dir, "old-module.dll"), "dll");
        File.WriteAllText(Path.Combine(_dir, "old-module.dll.sig"), "sig");
        File.WriteAllText(Path.Combine(_dir, "hand-dropped.dll"), "dll");

        var statuses = CreateSut().GetStatuses();

        Assert.Equal(ModuleInstallState.Installed, statuses["old-module"].State);
        Assert.Null(statuses["old-module"].InstalledVersion);
        Assert.False(statuses.ContainsKey("hand-dropped"));
    }

    [Fact]
    public void Uninstall_NotLoaded_DeletesImmediately()
    {
        PutModule("events", "1.0.0");
        var sut = CreateSut();

        sut.Uninstall("events");

        Assert.False(File.Exists(Path.Combine(_dir, "events.dll")));
        Assert.False(File.Exists(Path.Combine(_dir, "events.dll.sig")));
        Assert.Equal(0, sut.PendingChangeCount());
        Assert.Empty(sut.GetStatuses());
    }

    [Fact]
    public void Uninstall_Loaded_IsStagedAndAppliedOnNextStart()
    {
        PutModule("events", "1.0.0");
        var sut = CreateSut("events.dll");

        sut.Uninstall("events");

        Assert.True(File.Exists(Path.Combine(_dir, "events.dll")));
        Assert.Equal(ModuleInstallState.PendingRemoval, sut.GetStatuses()["events"].State);
        Assert.Equal(1, sut.PendingChangeCount());

        PluginInstaller.ApplyPendingChanges(_dir);

        Assert.False(File.Exists(Path.Combine(_dir, "events.dll")));
        Assert.False(File.Exists(Path.Combine(_dir, "events.dll.sig")));
        Assert.Equal(0, CreateSut().PendingChangeCount());
        Assert.Empty(CreateSut().GetStatuses());
    }

    [Fact]
    public void ApplyPendingChanges_ReplacesDllAndSig()
    {
        PutModule("events", "1.0.0");
        var pending = Directory.CreateDirectory(Path.Combine(_dir, ".pending")).FullName;
        File.WriteAllText(Path.Combine(pending, "events.dll"), "new-dll");
        File.WriteAllText(Path.Combine(pending, "events.dll.sig"), "new-sig");
        Assert.Equal(ModuleInstallState.PendingInstall, CreateSut().GetStatuses()["events"].State);

        PluginInstaller.ApplyPendingChanges(_dir);

        Assert.Equal("new-dll", File.ReadAllText(Path.Combine(_dir, "events.dll")));
        Assert.Equal("new-sig", File.ReadAllText(Path.Combine(_dir, "events.dll.sig")));
        Assert.Empty(Directory.GetFiles(pending));
    }

    [Theory]
    [InlineData("1.2.0",   "1.1.9",   true)]
    [InlineData("1.2",     "1.2.0.0", false)]
    [InlineData("1.0.0",   "1.0.0",   false)]
    [InlineData("1.0.0",   "2.0.0",   false)]
    [InlineData("1.0.0",   null,      false)]   // version unknown: don't nag
    [InlineData("1.0-rc2", "1.0-rc1", true)]    // non-numeric: any difference counts
    public void IsNewer(string catalog, string? installed, bool expected)
        => Assert.Equal(expected, PluginInstaller.IsNewer(catalog, installed));

    [Fact]
    public void IsSdkCompatible_ComparesWithHostSdk()
    {
        var host = PluginInstaller.HostSdkVersion;
        Assert.True(PluginInstaller.IsSdkCompatible(null));
        Assert.True(PluginInstaller.IsSdkCompatible($"{host.Major}.{host.Minor}"));
        Assert.False(PluginInstaller.IsSdkCompatible($"{host.Major + 1}.0.0"));
    }

    // -- Modules that need others (ITrionPlugin.Requires) ---------------------------------------

    private void PutModules(params InstalledModule[] modules)
    {
        foreach (var m in modules)
        {
            File.WriteAllText(Path.Combine(_dir, m.FileName), "dll");
            File.WriteAllText(Path.Combine(_dir, m.FileName + ".sig"), "sig");
        }
        File.WriteAllText(Path.Combine(_dir, "installed-modules.json"), JsonSerializer.Serialize(modules));
    }

    [Fact]
    public void Uninstall_IsRefused_WhileAnInstalledModuleNeedsIt()
    {
        PutModules(
            new InstalledModule("database-access", "1.0.0", "database-access.dll", "00", DateTimeOffset.UtcNow),
            new InstalledModule("game-website", "1.0.0", "game-website.dll", "00", DateTimeOffset.UtcNow, Requires: ["database-access"]));
        var sut = CreateSut();

        var ex = Assert.Throws<InvalidOperationException>(() => sut.Uninstall("database-access"));
        Assert.Contains("game-website", ex.Message);
        Assert.True(File.Exists(Path.Combine(_dir, "database-access.dll")));

        // Once the module that needs it is gone, it can go too
        sut.Uninstall("game-website");
        sut.Uninstall("database-access");
        Assert.False(File.Exists(Path.Combine(_dir, "database-access.dll")));
    }

    [Fact]
    public void Uninstall_IsRefused_WhileALoadedModuleSaysItNeedsIt()
    {
        PutModule("database-access", "1.0.0");
        var sut = new PluginInstaller(_dir, null!)
        {
            RequiredBy = slug => slug == "database-access" ? [("game-website", "Game Website")] : [],
        };

        var ex = Assert.Throws<InvalidOperationException>(() => sut.Uninstall("database-access"));
        Assert.Contains("Game Website", ex.Message);
    }

    [Theory]
    [InlineData("database-access", true)]
    [InlineData("a1", true)]
    [InlineData("", false)]
    [InlineData("Database", false)]
    [InlineData("../x", false)]
    [InlineData("a b", false)]
    [InlineData(null, false)]
    public void OnlyPlainSlugsAreAskedOfTheStore(string? slug, bool ok) =>
        Assert.Equal(ok, PluginInstaller.IsSlug(slug));
}
