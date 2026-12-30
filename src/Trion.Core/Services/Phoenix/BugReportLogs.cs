using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Trion.Plugins.Sdk.Phoenix;
using Trion.Plugins.Sdk.Platform;

namespace Trion.Core.Services.Phoenix;

/// <summary>
/// The log files a bug report carries when "attach today's log files" is on: today's file of Trion
/// (trion-yyyyMMdd.log, UTC like the logger names it) and of Trion Agent, whose log holds the game servers'
/// output on Windows, plus system.txt (version, system, its language, code page and time zone: what a fault
/// on a Windows in another language needs). Packed into one zip that stays under Phoenix's 10 MB: a file too
/// large keeps its end, where the fault is. signin.log and the audit log are never sent.
/// </summary>
public static class BugReportLogs
{
    /// <summary>Phoenix takes 10 MB; a little room for the form around it.</summary>
    public const int MaxZipBytes = 9_500_000;

    /// <summary>Where the logs are: Trion's own folder, then the agent's (Windows: agent\Logs next to Trion;
    /// Linux service: /var/log/trion/agent next to /var/log/trion/web).</summary>
    public static IReadOnlyList<(string Label, string Folder)> Folders(string trionFolder)
    {
        var list = new List<(string, string)> { ("trion", trionFolder) };
        var agentNextToProgram = Path.Combine(AppContext.BaseDirectory, "agent", "Logs");
        list.Add(("agent", agentNextToProgram));
        if (Path.GetFileName(trionFolder.TrimEnd('/', '\\')) == "web" && Path.GetDirectoryName(trionFolder.TrimEnd('/', '\\')) is { } parent)
            list.Add(("agent", Path.Combine(parent, "agent")));
        return list.DistinctBy(f => Path.GetFullPath(f.Item2)).ToList();
    }

    /// <summary>Today's files that would be attached, by their name in the zip.</summary>
    public static IReadOnlyList<(string Name, string Path)> TodaysFiles(string trionFolder, DateTime? utcToday = null)
    {
        var name  = $"trion-{(utcToday ?? DateTime.UtcNow).Date:yyyyMMdd}.log";
        var files = new List<(string, string)>();
        foreach (var (label, folder) in Folders(trionFolder))
        {
            var path = Path.Combine(folder, name);
            try { if (File.Exists(path)) files.Add(($"{label}/{name}", path)); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
        }
        return files;
    }

    public static IReadOnlyList<BugReportLogFile> List(string trionFolder)
    {
        var list = TodaysFiles(trionFolder).Select(f => new BugReportLogFile(f.Name, SizeOf(f.Path))).ToList();
        list.Add(new BugReportLogFile("system.txt", Encoding.UTF8.GetByteCount(SystemInfo())));
        return list;
    }

    /// <summary>The zip, at most <see cref="MaxZipBytes"/>: each file whole while it fits, else its last part.</summary>
    public static byte[] Zip(string trionFolder)
    {
        var files = TodaysFiles(trionFolder);
        var info  = SystemInfo();
        for (long keep = 128L * 1024 * 1024; ; keep /= 2)
        {
            var zip = Build(files, info, keep);
            if (zip.Length <= MaxZipBytes || keep <= 64 * 1024) return zip;
        }
    }

    private static byte[] Build(IReadOnlyList<(string Name, string Path)> files, string info, long keepBytes)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("system.txt", CompressionLevel.Optimal).Open(), new UTF8Encoding(false)))
                w.Write(info);

            foreach (var (name, path) in files)
            {
                try
                {
                    // The logger keeps today's file open: read it shared
                    using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var dst = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                    if (src.Length > keepBytes)
                    {
                        var skipped = src.Length - keepBytes;
                        src.Seek(skipped, SeekOrigin.Begin);
                        var note = Encoding.UTF8.GetBytes($"[... the first {skipped:N0} bytes are left out, so the report stays under 10 MB ...]\n");
                        dst.Write(note);
                    }
                    src.CopyTo(dst);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }
        }
        return ms.ToArray();
    }

    /// <summary>What a fault on another machine needs to be understood, nothing personal beyond the folder Trion runs from.</summary>
    public static string SystemInfo()
    {
        var culture = CultureInfo.CurrentCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"Trion:            {HostPlatform.TrionVersion}");
        sb.AppendLine($"System:           {HostPlatform.OsName} ({RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"Runtime:          {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Language:         {culture.Name} (UI {CultureInfo.CurrentUICulture.Name}, installed {CultureInfo.InstalledUICulture.Name})");
        sb.AppendLine($"ANSI code page:   {culture.TextInfo.ANSICodePage} (OEM {culture.TextInfo.OEMCodePage})");
        var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
        sb.AppendLine($"Time zone:        {TimeZoneInfo.Local.Id} (UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset:hh\\:mm})");
        sb.AppendLine($"Program folder:   {AppContext.BaseDirectory}");
        sb.AppendLine($"Folder is ASCII:  {AppContext.BaseDirectory.All(c => c < 128)}");
        sb.AppendLine($"Written (UTC):    {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        return sb.ToString();
    }

    private static long SizeOf(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return 0; }
    }
}
