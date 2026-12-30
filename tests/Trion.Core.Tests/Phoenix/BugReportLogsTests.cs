using System.IO.Compression;
using Trion.Core.Services.Phoenix;
using Xunit;

namespace Trion.Core.Tests.Phoenix;

public sealed class BugReportLogsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "trion-buglogs-" + Guid.NewGuid().ToString("N"));
    private readonly string _web;
    private readonly string _agent;
    private readonly string _today = $"trion-{DateTime.UtcNow:yyyyMMdd}.log";

    public BugReportLogsTests()
    {
        _web   = Path.Combine(_root, "web");
        _agent = Path.Combine(_root, "agent");
        Directory.CreateDirectory(_web);
        Directory.CreateDirectory(_agent);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Attaches_todays_files_of_trion_and_the_agent_and_nothing_else()
    {
        File.WriteAllText(Path.Combine(_web, _today), "web line\n");
        File.WriteAllText(Path.Combine(_agent, _today), "[worldserver] crashed\n");
        File.WriteAllText(Path.Combine(_web, "trion-20200101.log"), "old");
        File.WriteAllText(Path.Combine(_web, "signin.log"), "1.2.3.4 admin");

        var names = BugReportLogs.List(_web).Select(f => f.Name).ToArray();
        Assert.Equal([$"trion/{_today}", $"agent/{_today}", "system.txt"], names);

        using var zip = new ZipArchive(new MemoryStream(BugReportLogs.Zip(_web)));
        Assert.Equal(["system.txt", $"trion/{_today}", $"agent/{_today}"], zip.Entries.Select(e => e.FullName).ToArray());
        using var agent = new StreamReader(zip.GetEntry($"agent/{_today}")!.Open());
        Assert.Equal("[worldserver] crashed\n", agent.ReadToEnd());
        using var info = new StreamReader(zip.GetEntry("system.txt")!.Open());
        Assert.Contains("ANSI code page", info.ReadToEnd());
    }

    [Fact]
    public void A_file_too_large_keeps_its_end()
    {
        // Random text barely compresses: 30 MB cannot fit in 9.5 MB whole
        var rnd   = new Random(1);
        var chars = new char[30_000_000];
        for (var i = 0; i < chars.Length; i++) chars[i] = (char)rnd.Next(33, 127);
        File.WriteAllText(Path.Combine(_web, _today), new string(chars) + "\nTHE END\n");

        var bytes = BugReportLogs.Zip(_web);
        Assert.True(bytes.Length <= BugReportLogs.MaxZipBytes);
        using var zip  = new ZipArchive(new MemoryStream(bytes));
        using var text = new StreamReader(zip.GetEntry($"trion/{_today}")!.Open());
        var content = text.ReadToEnd();
        Assert.StartsWith("[... the first", content);
        Assert.EndsWith("THE END\n", content);
    }

    [Fact]
    public void Opens_a_file_the_logger_still_writes()
    {
        var path = Path.Combine(_web, _today);
        using var writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        writer.Write("still open\n");

        using var zip = new ZipArchive(new MemoryStream(BugReportLogs.Zip(_web)));
        Assert.NotNull(zip.GetEntry($"trion/{_today}"));
    }
}
