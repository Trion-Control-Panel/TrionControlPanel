using System.Text.Json;
using Trion.Core.Abstractions.Services;
using Trion.Core.Abstractions.Settings;
using Trion.Core.Services.Orchestration;
using Trion.Core.Services.Repack;

namespace Trion.Core.Tests.Orchestration;

/// <summary>Servers the user set up themselves: found in their folder, kept with the repacks, never deleted.</summary>
public sealed class CustomServerServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"trion-custom-{Guid.NewGuid():N}");
    private readonly InstalledRepackStore _store = new(new InMemorySettings());
    private readonly StopRecorder _orchestrator = new();
    private readonly CustomServerService _sut;

    public CustomServerServiceTests()
    {
        Directory.CreateDirectory(_root);
        _sut = new CustomServerService(_store, _orchestrator);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // A program as this system runs it: worldserver.exe on Windows, an ELF worldserver elsewhere
    private void Program(string relativeDir, string name)
    {
        var dir = Path.Combine(_root, relativeDir);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, OperatingSystem.IsWindows() ? name + ".exe" : name);
        File.WriteAllBytes(file, OperatingSystem.IsWindows() ? [(byte)'M', (byte)'Z'] : [0x7F, (byte)'E', (byte)'L', (byte)'F', 2]);
    }

    private CustomServerInput Input(string name = "My Realm", string? folder = null) =>
        new(name, folder ?? _root, "AzerothCore", "wotlk");

    [Fact]
    public void Check_finds_the_programs_one_folder_down()
    {
        Program("bin", "worldserver");
        Program("bin", "authserver");

        var found = CustomServerService.Check(Input());

        Assert.True(found.FolderExists);
        Assert.Empty(found.Problems);
        Assert.EndsWith(OperatingSystem.IsWindows() ? "worldserver.exe" : "worldserver", found.World);
        Assert.EndsWith(OperatingSystem.IsWindows() ? "authserver.exe" : "authserver", found.Auth);
    }

    [Fact]
    public void Check_names_what_is_missing()
    {
        Program("bin", "worldserver");
        var found = CustomServerService.Check(Input());
        Assert.Null(found.Auth);
        Assert.Contains(found.Problems, p => p.Contains("auth server"));

        Assert.False(CustomServerService.Check(Input(folder: Path.Combine(_root, "nope"))).FolderExists);
        Assert.NotEmpty(CustomServerService.Check(Input(folder: "relative/path")).Problems);
    }

    [Fact]
    public void A_program_Trion_Agent_would_not_start_is_refused()
    {
        Program("bin", "worldserver");
        Program("bin", "myauth");
        var found = CustomServerService.Check(Input() with { AuthExecutable = Path.Combine("bin", OperatingSystem.IsWindows() ? "myauth.exe" : "myauth") });
        Assert.Contains(found.Problems, p => p.Contains("Trion starts only programs named"));
    }

    [Fact]
    public void A_Windows_build_is_named_on_Linux()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_root, "bin"));
        File.WriteAllText(Path.Combine(_root, "bin", "worldserver.exe"), "MZ");
        File.WriteAllText(Path.Combine(_root, "bin", "authserver.exe"), "MZ");
        Assert.Contains(CustomServerService.Check(Input()).Problems, p => p.Contains("Windows build"));
    }

    [Fact]
    public async Task Added_servers_become_startable_profiles_and_are_not_repacks()
    {
        Program("bin", "worldserver");
        Program("bin", "authserver");

        var server = await _sut.AddAsync(Input());

        Assert.StartsWith(CustomServerService.IdPrefix, server.Slug);
        Assert.True(server.Custom);
        var profiles = await new ServerProfileRegistry(_store).GetAllAsync();
        Assert.Equal(2, profiles.Count);
        Assert.All(profiles, p => Assert.Equal(server.Slug, p.Repack.Slug));
    }

    [Fact]
    public async Task Names_are_unique_and_a_folder_with_problems_is_refused()
    {
        Program("bin", "worldserver");
        Program("bin", "authserver");
        await _sut.AddAsync(Input());

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.AddAsync(Input("my realm")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.AddAsync(Input("Other", Path.Combine(_root, "nope"))));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.AddAsync(Input("  ")));
    }

    [Fact]
    public async Task Remove_stops_its_servers_and_keeps_the_files()
    {
        Program("bin", "worldserver");
        Program("bin", "authserver");
        var server = await _sut.AddAsync(Input());

        await _sut.RemoveAsync(server.Slug);

        Assert.Empty(await _sut.GetAllAsync());
        Assert.Contains(ServerProfileRegistry.IdFor(server.Slug, ServerRole.World), _orchestrator.Stopped);
        Assert.Contains(ServerProfileRegistry.IdFor(server.Slug, ServerRole.Auth), _orchestrator.Stopped);
        Assert.True(Directory.Exists(Path.Combine(_root, "bin")));
    }

    [Fact]
    public async Task A_repack_is_not_a_custom_server()
    {
        await _store.UpsertAsync(new InstalledRepack("wotlk-ac", "azerothcore", "AC", "AzerothCore", "wotlk", "1.0", "free",
            _root, null, null, DateTimeOffset.UtcNow));
        Assert.Empty(await _sut.GetAllAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.RemoveAsync("wotlk-ac"));
    }

    [Fact]
    public void Ids_are_safe_and_depend_on_the_folder()
    {
        var a = CustomServerService.IdFor("My Realm!! 3.3.5", _root);
        Assert.Matches("^custom-my-realm-3-3-5-[0-9a-f]{6}$", a);
        Assert.NotEqual(a, CustomServerService.IdFor("My Realm!! 3.3.5", Path.Combine(_root, "other")));
    }

    private sealed class StopRecorder : IEmulatorOrchestrator
    {
        public List<string> Stopped { get; } = [];
        public Task StartAsync(EmulatorProfile profile, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(string profileId, CancellationToken ct = default) { Stopped.Add(profileId); return Task.CompletedTask; }
        public Task RestartAsync(string profileId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<OrchestratorStatus> GetStatusAsync(string profileId) => Task.FromResult(new OrchestratorStatus(profileId, ProcessState.Stopped, null, null, 0));
        public IReadOnlyList<OrchestratorStatus> GetAllStatuses() => [];
    }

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
