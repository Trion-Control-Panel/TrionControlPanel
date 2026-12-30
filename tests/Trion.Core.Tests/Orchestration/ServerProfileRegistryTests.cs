using System.Text.Json;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Services.Orchestration;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Orchestration;

public sealed class ServerProfileRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"trion-registry-{Guid.NewGuid():N}");

    public ServerProfileRegistryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private string Touch(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }

    private static InstalledRepack Repack(string slug, string? world, string? auth) =>
        new(slug, "azerothcore", "Test Realm", "AzerothCore", "wotlk", "1.0", "free", "/srv", world, auth, DateTimeOffset.UtcNow);

    // -- Working directory -----------------------------------------------------------

    [Fact]
    public void A_server_with_configs_beside_its_bin_folder_starts_in_the_install_folder()
    {
        var exe = Touch("argus/bin/bnetserver");
        Touch("argus/configs/bnetserver.conf");
        Assert.Equal(Path.Combine(_root, "argus"), ServerProfileRegistry.WorkingDirectoryFor(exe, Path.Combine(_root, "argus")));
    }

    [Fact]
    public void A_server_starts_in_its_own_folder_otherwise()
    {
        var exe = Touch("ac/bin/authserver");
        Touch("ac/etc/authserver.conf");
        Assert.Equal(Path.Combine(_root, "ac", "bin"), ServerProfileRegistry.WorkingDirectoryFor(exe, Path.Combine(_root, "ac")));
        var flat = Touch("repack/worldserver");
        Touch("repack/configs/worldserver.conf");
        Assert.Equal(Path.Combine(_root, "repack"), ServerProfileRegistry.WorkingDirectoryFor(flat, Path.Combine(_root, "repack")));
    }

    // -- FindExecutable ------------------------------------------------------------

    [Fact]
    public void FindExecutable_UsesHint_WhenPresent()
    {
        var expected = Touch(Path.Combine("bin", Exe("worldserver")));

        var found = InstalledRepackStore.FindExecutable(_root, "bin/worldserver.exe", InstalledRepackStore.WorldFallbacks);

        Assert.Equal(Path.GetFullPath(expected), found);
    }

    [Fact]
    public void FindExecutable_FallsBackToKnownNames_OneLevelDeep()
    {
        var expected = Touch(Path.Combine("bin", Exe("authserver")));

        var found = InstalledRepackStore.FindExecutable(_root, "missing/nothing.exe", InstalledRepackStore.AuthFallbacks);

        Assert.Equal(Path.GetFullPath(expected), found);
    }

    [Fact]
    public void FindExecutable_IgnoresHintThatEscapesInstallDirectory()
    {
        // A file named like an allowed server binary, but outside the install dir.
        var outside = Path.Combine(Path.GetTempPath(), $"trion-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, Exe("worldserver")), "");
        try
        {
            var hint  = Path.Combine("..", Path.GetFileName(outside), "worldserver.exe");
            var found = InstalledRepackStore.FindExecutable(_root, hint, InstalledRepackStore.WorldFallbacks);

            Assert.Null(found);
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void A_Windows_build_has_no_servers_on_Linux_and_is_named_as_such()
    {
        Touch(Path.Combine("bin", "worldserver.exe"));
        Assert.True(RepackInstaller.IsWindowsBuild(_root));
        var found = InstalledRepackStore.FindExecutable(_root, "bin/worldserver.exe", InstalledRepackStore.WorldFallbacks);
        if (OperatingSystem.IsWindows()) Assert.NotNull(found);
        else Assert.Null(found);
    }

    [Fact]
    public void MarkExecutables_gives_programs_their_executable_bit_back()
    {
        if (OperatingSystem.IsWindows()) return;   // no Unix permissions
        var elf    = Touch(Path.Combine("bin", "worldserver"));
        var script = Touch("start.sh");
        var conf   = Touch(Path.Combine("bin", "worldserver.conf"));
        File.WriteAllBytes(elf, [0x7F, (byte)'E', (byte)'L', (byte)'F', 2]);
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine);
        foreach (var f in new[] { elf, script, conf })
            File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

        RepackInstaller.MarkExecutables(_root);

        Assert.True(File.GetUnixFileMode(elf).HasFlag(UnixFileMode.UserExecute | UnixFileMode.GroupExecute));
        Assert.False(File.GetUnixFileMode(elf).HasFlag(UnixFileMode.OtherExecute));
        Assert.True(File.GetUnixFileMode(script).HasFlag(UnixFileMode.UserExecute));
        Assert.False(File.GetUnixFileMode(conf).HasFlag(UnixFileMode.UserExecute));
    }

    [Fact]
    public void WriteProblem_names_a_folder_Trion_cannot_write()
    {
        Assert.Null(RepackInstaller.WriteProblem(Path.Combine(_root, "new", "folder")));
        var file = Touch("a-file");
        Assert.NotNull(RepackInstaller.WriteProblem(Path.Combine(file, "below")));
    }

    // -- Registry ------------------------------------------------------------------

    [Fact]
    public async Task GetAll_YieldsWorldAndAuthProfilePerRepack()
    {
        var store = new InstalledRepackStore(new InMemorySettings());
        await store.UpsertAsync(Repack("wotlk-ac", "/srv/bin/worldserver", "/srv/bin/authserver"));

        var all = await new ServerProfileRegistry(store).GetAllAsync();

        Assert.Equal(["wotlk-ac:auth", "wotlk-ac:world"], all.Select(s => s.Id).Order());
        Assert.Equal("/srv/bin/worldserver", all.Single(s => s.Role == ServerRole.World).Profile.ExecutablePath);
    }

    [Fact]
    public async Task GetAll_SkipsRoleWhoseExecutableWasNotFound()
    {
        var store = new InstalledRepackStore(new InMemorySettings());
        await store.UpsertAsync(Repack("tbc", "/srv/bin/mangosd", auth: null));

        var all = await new ServerProfileRegistry(store).GetAllAsync();

        Assert.Equal("tbc:world", Assert.Single(all).Id);
    }

    [Fact]
    public async Task Find_UnknownId_ReturnsNull()
    {
        var store = new InstalledRepackStore(new InMemorySettings());
        await store.UpsertAsync(Repack("wotlk-ac", "/srv/bin/worldserver", "/srv/bin/authserver"));

        Assert.Null(await new ServerProfileRegistry(store).FindAsync("/usr/bin/bash"));
    }

    [Fact]
    public async Task Upsert_ReplacesExistingSlug()
    {
        var store = new InstalledRepackStore(new InMemorySettings());
        await store.UpsertAsync(Repack("wotlk-ac", "/old/worldserver", "/old/authserver"));
        await store.UpsertAsync(Repack("wotlk-ac", "/new/worldserver", "/new/authserver"));

        var repack = Assert.Single(await store.GetAllAsync());
        Assert.Equal("/new/worldserver", repack.WorldExecutable);
    }

    /// <summary>JSON round-trips like the real repository, so serialization bugs surface here too.</summary>
    private sealed class InMemorySettings : ISettingsRepository
    {
        private readonly Dictionary<string, string> _values = [];

        public Task<T?> GetAsync<T>(string key, CancellationToken ct = default) =>
            Task.FromResult(_values.TryGetValue(key, out var json) ? JsonSerializer.Deserialize<T>(json) : default);

        public Task SetAsync<T>(string key, T value, CancellationToken ct = default)
        {
            _values[key] = JsonSerializer.Serialize(value);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken ct = default)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }
    }
}
