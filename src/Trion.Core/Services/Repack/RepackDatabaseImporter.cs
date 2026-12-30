using System.Diagnostics;
using MySqlConnector;
using Trion.Core.Abstractions.Settings;

namespace Trion.Core.Services.Repack;

/// <summary>
/// Fills a repack's new databases from the SQL files its package brings (repack-manifest.json's databaseSteps:
/// RepackService puts the world database there for cores that do not fill theirs themselves, e.g. vMaNGOS' dumps).
/// Each file goes into its database through MySQL's own client, as the admin login Trion keeps for its MySQL;
/// a database that already has tables is left alone, so a repair or an update never overwrites a world.
/// AzerothCore and TrinityCore fill their databases themselves at the first start: for them the manifest has no
/// steps, but their updater needs MySQL's client too (<see cref="PointServersAtClient"/>).
/// The manifest's databaseUpdates run after that at every install, update, repair and Clear databases
/// (<see cref="UpdateAsync"/>): vMaNGOS' migrations, CMaNGOS' core updates (guarded: a refused first statement means
/// "applied before").
/// </summary>
public sealed class RepackDatabaseImporter
{
    private readonly ISettingsRepository _settings;

    public RepackDatabaseImporter(ISettingsRepository settings) => _settings = settings;

    /// <summary>One checked step: the database and the file's full path.</summary>
    public sealed record Step(string Database, string FilePath, bool Guarded = false);

    /// <summary>
    /// The manifest's steps as they may run, or why not (<paramref name="problem"/>). The manifest is a file in the
    /// install folder: a step may only name one of the manifest's own databases and a .sql file inside that folder.
    /// </summary>
    public static IReadOnlyList<Step>? Check(RepackManifest manifest, string installDirectory, out string? problem) =>
        Check(manifest, manifest.DatabaseSteps, installDirectory, out problem);

    /// <inheritdoc cref="Check(RepackManifest, string, out string?)"/>
    public static IReadOnlyList<Step>? Check(RepackManifest manifest, IReadOnlyList<RepackDatabaseStep> list, string installDirectory, out string? problem)
    {
        problem = null;
        var root = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var databases = manifest.AllDatabases().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var steps = new List<Step>();
        foreach (var s in list)
        {
            if (!databases.Contains(s.Database) || !System.Text.RegularExpressions.Regex.IsMatch(s.Database, @"\A[A-Za-z0-9_]{1,64}\z"))
            {
                problem = $"repack-manifest.json: an import names the database \"{s.Database}\", which is not one of this repack's.";
                return null;
            }
            var relative = s.File.Replace('\\', '/');
            if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('/').Contains("..") ||
                !relative.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            {
                problem = $"repack-manifest.json: an import names the file \"{s.File}\", which is not a .sql file of this repack.";
                return null;
            }
            var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                problem = $"repack-manifest.json: the import file \"{s.File}\" is outside the repack's folder.";
                return null;
            }
            if (!File.Exists(path))
            {
                problem = $"The package has no {s.File}, which its manifest wants imported.";
                return null;
            }
            steps.Add(new Step(s.Database, path, s.Guarded));
        }
        return steps;
    }

    /// <summary>Runs the manifest's imports, each into a database that is still empty. Nothing to do is a success.</summary>
    public async Task<(bool Success, string Message)> ImportAsync(
        RepackManifest manifest, string installDirectory, Func<string, Task>? report = null, CancellationToken ct = default)
    {
        if (manifest.DatabaseSteps.Count == 0) return (true, "");
        if (Check(manifest, installDirectory, out var problem) is not { } steps) return (false, problem!);
        if (!string.IsNullOrWhiteSpace(manifest.DbHost) && manifest.DbHost.Trim() is not ("127.0.0.1" or "localhost" or "::1"))
            return (false, "repack-manifest.json: the database must be on this machine (127.0.0.1).");
        if (FindClient() is not { } client)
            return (false, "MySQL's client program (mysql) was not found, so the databases could not be filled. Install MySQL in Trion, then use Repair.");

        var (user, pass) = await Trion.Core.Setup.LocalMySql.AdminLoginAsync(_settings, ct);
        var port = int.TryParse(manifest.DbPort, out var p) ? p : 3306;

        // The login goes to the client in a file only this account reads, never on its command line
        var login = await WriteLoginAsync(user!, pass, port, ct);
        try
        {
            int done = 0, kept = 0;
            // Decided before anything is imported: several files may go into one database
            var empty = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var db in steps.Select(s => s.Database).Distinct(StringComparer.OrdinalIgnoreCase))
                empty[db] = await IsEmptyAsync(db, port, user!, pass, ct);

            foreach (var step in steps)
            {
                ct.ThrowIfCancellationRequested();
                if (!empty[step.Database]) { kept++; continue; }
                var name = Path.GetFileName(step.FilePath);
                if (report is not null)
                    await report($"Filling {step.Database} from {name} ({new FileInfo(step.FilePath).Length / 1048576:N0} MB)...");
                if (await RunClientAsync(client, login, step, ct) is { } error)
                    return (false, $"Importing {name} into {step.Database} failed: {error}");
                done++;
            }
            return (true, kept == 0
                ? $"Filled the databases from {done} file(s)."
                : $"Filled the databases from {done} file(s); {kept} skipped because their database already has tables.");
        }
        catch (MySqlException ex)
        {
            return (false, $"MySQL error {ex.Number}: {ex.Message}. Check the MySQL admin credentials.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"The databases could not be filled: {ex.Message}");
        }
        finally
        {
            try { File.Delete(login); } catch { /* temp */ }
        }
    }

    /// <summary>
    /// Runs the manifest's database updates, in order, into databases that exist (after <see cref="ImportAsync"/>).
    /// A guarded update whose first statement does not fit (MySQL error 1054 on a <c>required_</c> column) was applied
    /// before or is not due: skipped. Nothing to do is a success.
    /// </summary>
    public async Task<(bool Success, string Message)> UpdateAsync(
        RepackManifest manifest, string installDirectory, Func<string, Task>? report = null, CancellationToken ct = default)
    {
        if (manifest.DatabaseUpdates.Count == 0) return (true, "");
        if (Check(manifest, manifest.DatabaseUpdates, installDirectory, out var problem) is not { } steps) return (false, problem!);
        if (!string.IsNullOrWhiteSpace(manifest.DbHost) && manifest.DbHost.Trim() is not ("127.0.0.1" or "localhost" or "::1"))
            return (false, "repack-manifest.json: the database must be on this machine (127.0.0.1).");
        if (FindClient() is not { } client)
            return (false, "MySQL's client program (mysql) was not found, so the database updates could not run. Install MySQL in Trion, then use Repair.");

        var (user, pass) = await Trion.Core.Setup.LocalMySql.AdminLoginAsync(_settings, ct);
        var port  = int.TryParse(manifest.DbPort, out var p) ? p : 3306;
        var login = await WriteLoginAsync(user!, pass, port, ct);
        try
        {
            int ran = 0, skipped = 0;
            for (var i = 0; i < steps.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var step = steps[i];
                var name = Path.GetFileName(step.FilePath);
                if (report is not null && (i % 10 == 0 || steps.Count < 20))
                    await report($"Updating the databases ({i + 1}/{steps.Count}): {name}...");
                var error = await RunClientAsync(client, login, step, ct);
                if (error is null) { ran++; continue; }
                if (step.Guarded && IsGuardRefusal(error)) { skipped++; continue; }
                return (false, $"The database update {name} for {step.Database} failed: {error}");
            }
            return (true, skipped == 0
                ? $"Ran {ran} database update(s)."
                : $"Ran {ran} database update(s); {skipped} were applied before.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, $"The database updates could not run: {ex.Message}");
        }
        finally
        {
            try { File.Delete(login); } catch { /* temp */ }
        }
    }

    /// <summary>CMaNGOS' guard: the update's first statement renames a <c>required_</c> column the database does not have (yet).</summary>
    public static bool IsGuardRefusal(string error) =>
        error.Contains("1054", StringComparison.Ordinal) && error.Contains("required_", StringComparison.OrdinalIgnoreCase);

    /// <summary>The admin login for MySQL's client, in a file only this account reads, never on its command line.</summary>
    private static async Task<string> WriteLoginAsync(string user, string pass, int port, CancellationToken ct)
    {
        var login = Path.Combine(Path.GetTempPath(), $"trion-import-{Guid.NewGuid():N}.cnf");
        await using var stream = new FileStream(login, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync($"[client]\nhost=127.0.0.1\nport={port}\nuser=\"{Escape(user)}\"\npassword=\"{Escape(pass)}\"\nprotocol=TCP\n");
        return login;
    }

    /// <summary>
    /// AzerothCore's and TrinityCore's database updater runs MySQL's client: where the repack's configs leave
    /// <c>MySQLExecutable</c> empty and the client is not on PATH (Windows, with Trion's own MySQL), it is set to
    /// Trion's client. Returns how many config files were changed.
    /// </summary>
    public static int PointServersAtClient(RepackManifest manifest, string installDirectory)
    {
        if (!OperatingSystem.IsWindows() || FindClient() is not { } client) return 0;
        var changed = 0;
        IEnumerable<string> dirs = [installDirectory, .. Directory.GetDirectories(installDirectory)];
        foreach (var confName in new[] { manifest.WorldConf, manifest.AuthConf }.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct())
        {
            if (Path.GetFileName(confName) != confName) continue;
            foreach (var conf in dirs.Select(d => Path.Combine(d, confName)).Where(File.Exists))
            {
                var lines = File.ReadAllLines(conf);
                var index = Array.FindIndex(lines, l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*MySQLExecutable\s*=\s*""?\s*""?\s*$"));
                if (index < 0) continue;
                lines[index] = $"MySQLExecutable = \"{client.Replace('\\', '/')}\"";
                File.WriteAllLines(conf, lines, new System.Text.UTF8Encoding(false));
                changed++;
            }
        }
        return changed;
    }

    /// <summary>
    /// Writes the manifest's MySQL port (this machine's, see <see cref="RepackManifest.Load"/>) into the repack's
    /// configs: the second part of every <c>...DatabaseInfo = "host;port;user;password;name"</c> line (vMaNGOS:
    /// <c>...Database.Info</c>). A package is built with 3306; where MySQL listens elsewhere its servers would
    /// not find their databases. Returns how many config files were changed.
    /// </summary>
    public static int PointServersAtMySql(RepackManifest manifest, string installDirectory)
    {
        var knowsPort = int.TryParse(manifest.DbPort, out var port) && port is >= 1 and <= 65535;
        var line = new System.Text.RegularExpressions.Regex(@"^(\s*\w+Database\.?Info\s*=\s*""[^"";]*;)(\d{1,5})(;.*)$");
        // AzerothCore and TrinityCore keep the build machine's source folder in the program and read their database
        // files from there unless the config names another: an empty SourceDirectory becomes ".", the server's own
        // folder, where the package has them. Also in configs the user kept through an update
        var emptySource = new System.Text.RegularExpressions.Regex(@"^(\s*SourceDirectory\s*=\s*)""""\s*$");
        var readsSqlFromSource = manifest.BaseType is { } kind &&
            (kind.Equals("azerothcore", StringComparison.OrdinalIgnoreCase) || kind.Equals("trinitycore", StringComparison.OrdinalIgnoreCase));
        var changed = 0;
        // Every config of the repack (worldserver, authserver, dbimport...), in its folder or one below, and the
        // modules' configs (configs/modules/*.conf: mod-playerbots' PlayerbotsDatabaseInfo) one more below
        var below = Directory.GetDirectories(installDirectory);
        IEnumerable<string> dirs = [installDirectory, .. below, .. below.SelectMany(d => Directory.GetDirectories(d, "modules"))];
        foreach (var conf in dirs.SelectMany(d => Directory.GetFiles(d, "*.conf")))
        {
            var lines = File.ReadAllLines(conf);
            var touched = false;
            for (var i = 0; i < lines.Length; i++)
            {
                if (readsSqlFromSource && emptySource.Match(lines[i]) is { Success: true } source)
                {
                    lines[i] = source.Groups[1].Value + "\".\"";
                    touched = true;
                    continue;
                }
                var match = line.Match(lines[i]);
                if (!knowsPort || !match.Success || match.Groups[2].Value == manifest.DbPort) continue;
                lines[i] = match.Groups[1].Value + port + match.Groups[3].Value;
                touched = true;
            }
            if (!touched) continue;
            File.WriteAllLines(conf, lines, new System.Text.UTF8Encoding(false));
            changed++;
        }
        return changed;
    }

    /// <summary>
    /// MySQL's client: Trion's own on Windows (database\bin), else mysql or mariadb on PATH, else (Windows) the one
    /// of a MySQL or MariaDB installed with its own installer (Program Files, the newest), which is not on PATH.
    /// </summary>
    public static string? FindClient()
    {
        if (OperatingSystem.IsWindows())
        {
            var own = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "database", "bin", "mysql.exe");
            if (File.Exists(own)) return own;
        }
        var names = OperatingSystem.IsWindows() ? new[] { "mysql.exe", "mariadb.exe" } : ["mysql", "mariadb"];
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir.Trim().Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var (vendor, name) in new[] { ("MySQL", "mysql.exe"), ("MariaDB*", "mariadb.exe"), ("MariaDB*", "mysql.exe") })
            {
                try
                {
                    var roots = vendor.EndsWith('*')
                        ? Directory.GetDirectories(programs, vendor)
                        : Directory.Exists(Path.Combine(programs, vendor)) ? Directory.GetDirectories(Path.Combine(programs, vendor), "MySQL Server*") : [];
                    var found = roots.OrderByDescending(r => r, StringComparer.OrdinalIgnoreCase)
                        .Select(r => Path.Combine(r, "bin", name)).FirstOrDefault(File.Exists);
                    if (found is not null) return found;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next */ }
            }
        }
        return null;
    }

    private static async Task<bool> IsEmptyAsync(string database, int port, string user, string pass, CancellationToken ct)
    {
        await using var conn = new MySqlConnection(new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1", Port = (uint)port, UserID = user, Password = pass, ConnectionTimeout = 10,
        }.ConnectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new MySqlCommand("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = @db", conn);
        cmd.Parameters.AddWithValue("@db", database);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct)) == 0;
    }

    /// <summary>Null when the file went in; else what the client said.</summary>
    private static async Task<string?> RunClientAsync(string client, string login, Step step, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(client)
        {
            RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true,
        };
        // --defaults-extra-file must come first
        psi.ArgumentList.Add("--defaults-extra-file=" + login);
        psi.ArgumentList.Add("--default-character-set=utf8mb4");
        psi.ArgumentList.Add("--max-allowed-packet=1G");
        psi.ArgumentList.Add(step.Database);

        using var proc = Process.Start(psi)!;
        var errors = proc.StandardError.ReadToEndAsync(ct);
        var output = proc.StandardOutput.ReadToEndAsync(ct);
        try
        {
            await using (var file = File.OpenRead(step.FilePath))
                await file.CopyToAsync(proc.StandardInput.BaseStream, ct);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }
        catch (IOException)
        {
            // The client ended early (a SQL error closes its input): its own message says why
            await proc.WaitForExitAsync(ct);
        }
        await output;
        if (proc.ExitCode == 0) return null;
        var text = (await errors).Trim();
        var last = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0 && !l.Contains("Using a password", StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrEmpty(last) ? $"mysql ended with code {proc.ExitCode}" : last;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
