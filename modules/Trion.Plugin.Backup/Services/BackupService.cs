using System.Diagnostics;
using System.Globalization;
using MySqlConnector;
using Trion.Plugins.Sdk.Game;
using Trion.Plugins.Sdk.Notifications;
using Trion.Plugins.Sdk.Orchestration;
using Trion.Plugins.Sdk.Platform;
using Trion.Plugins.Sdk.Settings;

namespace Trion.Plugin.Backup.Services;

/// <summary>
/// Makes, sends, checks and restores backups. One backup at a time: the databases chosen (read out of Trion's
/// MySQL with its own login) and the game servers' configuration files become one file, encrypted when a
/// passphrase is set, which goes to every file destination; a MySQL destination gets the databases themselves.
/// </summary>
public sealed class BackupService(
    IGameServers servers, IServerConfigs configs, IPluginSettings settings, IPluginSecrets secrets, IServiceProvider host)
{
    public const string FailedTopic = "backup.failed";

    private const string TargetsKey = "backup.targets", OptionsKey = "backup.options", HistoryKey = "backup.history",
                         LastScheduledKey = "backup.last_scheduled", PassphraseKey = "backup_passphrase";
    private const int HistoryLength = 30;

    private readonly SemaphoreSlim _busy = new(1, 1);

    /// <summary>True while a backup, a check or a restore runs.</summary>
    public bool Running { get; private set; }
    /// <summary>What it is doing right now, for the page.</summary>
    public Note? Stage { get; private set; }
    public event Action? Changed;

    private void Say(string text, params object?[] args)
    {
        Stage = Note.Of(text, args);
        Changed?.Invoke();
    }

    // -- Settings ---------------------------------------------------------------------------

    public async Task<BackupOptions> GetOptionsAsync(CancellationToken ct = default) =>
        await settings.GetAsync<BackupOptions>(OptionsKey, ct) ?? new BackupOptions();

    public async Task SaveOptionsAsync(BackupOptions options, CancellationToken ct = default)
    {
        options.Hour       = Math.Clamp(options.Hour, 0, 23);
        options.EveryHours = Math.Clamp(options.EveryHours, 1, 168);
        options.Databases  = options.Databases.Where(SqlDump.IsSafeName).Distinct(StringComparer.Ordinal).ToList();
        if (options.Encrypt && !HasPassphrase) throw new BackupException("Set a passphrase before switching encryption on.");
        await settings.SetAsync(OptionsKey, options, ct);
    }

    public bool HasPassphrase => !string.IsNullOrEmpty(secrets.Get(PassphraseKey));

    public void SetPassphrase(string passphrase)
    {
        if (passphrase.Length < 12) throw new BackupException("The passphrase needs at least 12 characters.");
        secrets.Set(PassphraseKey, passphrase);
    }

    public async Task<List<BackupTarget>> GetTargetsAsync(CancellationToken ct = default) =>
        await settings.GetAsync<List<BackupTarget>>(TargetsKey, ct) ?? [];

    public bool HasSecret(BackupTarget target) => target.Id.Length > 0 && !string.IsNullOrEmpty(secrets.Get(SecretKey(target.Id)));

    /// <summary>Saves a destination (a new one gets its id). <paramref name="secret"/> null keeps the stored one.</summary>
    public async Task<BackupTarget> SaveTargetAsync(BackupTarget target, string? secret, CancellationToken ct = default)
    {
        target = target.Clone();
        target.Name = target.Name.Trim();
        target.Keep = Math.Clamp(target.Keep, 0, 1000);
        if (target.Name.Length is 0 or > 60) throw new BackupException("Give the destination a name.");
        Validate(target, secret ?? (target.Id.Length > 0 ? secrets.Get(SecretKey(target.Id)) : null) ?? "");

        var all = await GetTargetsAsync(ct);
        if (target.Id.Length == 0)
        {
            target.Id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            all.Add(target);
        }
        else
        {
            var at = all.FindIndex(t => t.Id == target.Id);
            if (at < 0) throw new BackupException("That destination is no longer there.");
            all[at] = target;
        }
        if (secret is not null) secrets.Set(SecretKey(target.Id), secret);
        await settings.SetAsync(TargetsKey, all, ct);
        return target;
    }

    public async Task DeleteTargetAsync(string id, CancellationToken ct = default)
    {
        var all = await GetTargetsAsync(ct);
        if (all.RemoveAll(t => t.Id == id) == 0) return;
        await settings.SetAsync(TargetsKey, all, ct);
        secrets.Set(SecretKey(id), null);
    }

    /// <summary>Reaches a destination as it is filled in (saved or not) and says whether it works.</summary>
    public async Task TestTargetAsync(BackupTarget target, string? secret, CancellationToken ct = default)
    {
        secret ??= (target.Id.Length > 0 ? secrets.Get(SecretKey(target.Id)) : null) ?? "";
        Validate(target, secret);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (target.Kind == TargetKind.MySql)
            {
                await using var source = await OpenSourceAsync(limit.Token);
                await using var other  = await OpenOtherAsync(target, secret, limit.Token);
                await RefuseSameServerAsync(source, other, limit.Token);
            }
            else await FileTarget(target, secret).TestAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BackupException("The destination did not answer within 30 seconds.");
        }
    }

    private static string SecretKey(string id) => "backup_t_" + id;

    private static void Validate(BackupTarget t, string secret)
    {
        switch (t.Kind)
        {
            case TargetKind.Folder:
                if (!Path.IsPathFullyQualified(t.Path.Trim())) throw new BackupException("Enter the folder as a full path.");
                break;
            case TargetKind.S3:
                if (t.Endpoint.Trim().Length > 0) Transport.Check(t.Endpoint);
                if (t.Bucket.Trim().Length == 0) throw new BackupException("Enter the bucket's name (lower-case letters, digits, dots and hyphens).");
                if (t.AccessKey.Trim().Length == 0 || secret.Length == 0) throw new BackupException("Enter the access key and the secret key.");
                break;
            case TargetKind.WebDav:
                Transport.Check(t.Url);
                break;
            case TargetKind.MySql:
                if (t.Host.Trim().Length == 0 || t.User.Trim().Length == 0) throw new BackupException("Enter the other MySQL server's address and user.");
                if (t.Port is < 1 or > 65535) throw new BackupException("The port is a number from 1 to 65535.");
                if (t.DatabasePrefix.Length > 0 && !SqlDump.IsSafeName(t.DatabasePrefix + "x")) throw new BackupException("The prefix may hold letters, digits, _ and - only.");
                break;
        }
    }

    private static IFileTarget FileTarget(BackupTarget target, string secret) => target.Kind switch
    {
        TargetKind.Folder => new FolderTarget(target),
        TargetKind.S3     => new S3Target(target, secret),
        TargetKind.WebDav => new WebDavTarget(target, secret),
        _                 => throw new BackupException("A MySQL destination keeps no backup files."),
    };

    private async Task<(BackupTarget Target, IFileTarget Files)> FileTargetAsync(string id, CancellationToken ct)
    {
        var target = (await GetTargetsAsync(ct)).FirstOrDefault(t => t.Id == id) ?? throw new BackupException("That destination is no longer there.");
        return (target, FileTarget(target, secrets.Get(SecretKey(id)) ?? ""));
    }

    // -- What there is to back up ------------------------------------------------------------

    /// <summary>The databases of Trion's MySQL (not the server's own).</summary>
    public async Task<IReadOnlyList<string>> GetDatabasesAsync(CancellationToken ct = default)
    {
        await using var source = await OpenSourceAsync(ct);
        return await SqlDump.DatabasesAsync(source, ct);
    }

    private async Task<MySqlConnection> OpenSourceAsync(CancellationToken ct)
    {
        var login = await servers.GetMySqlAdminAsync(ct);
        return await OpenAsync(new MySqlConnectionStringBuilder
        {
            Server = login.Host, Port = (uint)login.Port, UserID = login.User, Password = login.Password,
        }, "Trion's MySQL", ct);
    }

    private static Task<MySqlConnection> OpenOtherAsync(BackupTarget target, string password, CancellationToken ct) =>
        OpenAsync(new MySqlConnectionStringBuilder
        {
            Server = target.Host.Trim(), Port = (uint)target.Port, UserID = target.User.Trim(), Password = password,
            SslMode = target.RequireTls ? MySqlSslMode.Required : MySqlSslMode.Preferred,
        }, target.Name, ct);

    private static async Task<MySqlConnection> OpenAsync(MySqlConnectionStringBuilder login, string what, CancellationToken ct)
    {
        login.ConnectionTimeout     = 10;
        login.DefaultCommandTimeout = 0;
        login.CharacterSet          = "utf8mb4";
        login.TreatTinyAsBoolean    = false;
        login.AllowUserVariables    = true;
        login.AllowPublicKeyRetrieval = true;
        login.Pooling               = false;
        var conn = new MySqlConnection(login.ConnectionString);
        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch (MySqlException e)
        {
            await conn.DisposeAsync();
            throw new BackupException("{0} could not be opened: {1}", what, e.Message);
        }
    }

    /// <summary>A copy onto the server it is read from would drop the very tables being read.</summary>
    private static async Task RefuseSameServerAsync(MySqlConnection source, MySqlConnection other, CancellationToken ct)
    {
        static async Task<string> WhoAsync(MySqlConnection conn, CancellationToken ct)
        {
            await using var cmd = new MySqlCommand("SELECT CONCAT_WS('|', @@hostname, @@port, @@datadir, @@server_id)", conn);
            return Convert.ToString(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? "";
        }
        if (await WhoAsync(source, ct) == await WhoAsync(other, ct))
            throw new BackupException("That is the MySQL server Trion itself uses: a copy onto it would overwrite the databases it is made from.");
    }

    // -- A backup ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<BackupRun>> GetHistoryAsync(CancellationToken ct = default) =>
        await settings.GetAsync<List<BackupRun>>(HistoryKey, ct) ?? [];

    /// <summary>Called every minute by the module's background task: starts the backup that is due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        var options = await GetOptionsAsync(ct);
        if (options.Schedule == ScheduleKind.Off || Running) return;
        var last = await settings.GetAsync<DateTime?>(LastScheduledKey, ct);
        var now  = DateTime.UtcNow;
        var due  = options.Schedule == ScheduleKind.Daily
            ? DateTime.Now.Hour == options.Hour && (last is null || last.Value.ToLocalTime().Date != DateTime.Now.Date)
            : last is null || now - last.Value >= TimeSpan.FromHours(options.EveryHours);
        if (!due) return;
        await settings.SetAsync<DateTime?>(LastScheduledKey, now, ct);
        await RunAsync(manual: false, ct);
    }

    /// <summary>Makes a backup now. Null when another backup, check or restore is running.</summary>
    public async Task<BackupRun?> RunAsync(bool manual, CancellationToken ct = default)
    {
        if (!await _busy.WaitAsync(0, ct)) return null;
        Running = true;
        var watch   = Stopwatch.StartNew();
        var started = DateTime.UtcNow;
        var results = new List<TargetResult>();
        var work    = WorkFolder();
        string file = "";
        long bytes = 0;
        int databaseCount = 0, configCount = 0;
        Note? error = null;
        try
        {
            var options = await GetOptionsAsync(ct);
            var targets = (await GetTargetsAsync(ct)).Where(t => t.Enabled).ToList();
            if (targets.Count == 0) throw new BackupException("Add a destination first: there is nowhere to put the backup.");

            await using var source = await OpenSourceAsync(ct);
            var databases = await SqlDump.DatabasesAsync(source, ct);
            if (!options.AllDatabases) databases = databases.Where(d => options.Databases.Contains(d, StringComparer.Ordinal)).ToList();
            if (databases.Count == 0 && !options.Configs) throw new BackupException("Nothing is chosen to back up.");

            if (targets.Any(t => t.KeepsFiles))
            {
                var zip = Path.Combine(work, "backup.zip");
                await using (var archive = BackupArchive.Create(zip, HostPlatform.TrionVersion))
                {
                    foreach (var database in databases)
                    {
                        Say("Reading the database {0}", database);
                        await archive.AddAsync($"{BackupArchive.DatabaseFolder}{database}.sql",
                            stream => SqlDump.DumpAsync(source, database, new TextSqlSink(stream), ct));
                        databaseCount++;
                    }
                    if (options.Configs)
                    {
                        Say("Reading the configuration files");
                        configCount = await AddConfigsAsync(archive, ct);
                    }
                }

                var passphrase = options.Encrypt ? secrets.Get(PassphraseKey) : null;
                if (options.Encrypt && string.IsNullOrEmpty(passphrase)) throw new BackupException("Set a passphrase before switching encryption on.");
                file = BackupNames.New(started, passphrase is not null);
                var ready = zip;
                if (passphrase is not null)
                {
                    Say("Encrypting the backup");
                    ready = Path.Combine(work, "backup.tbk");
                    await BackupCrypto.EncryptAsync(zip, ready, passphrase, ct);
                    File.Delete(zip);
                }
                bytes = new FileInfo(ready).Length;

                foreach (var target in targets.Where(t => t.KeepsFiles))
                {
                    Say("Sending the backup to {0}", target.Name);
                    results.Add(await SendAsync(target, file, ready, ct));
                }
            }
            else databaseCount = databases.Count;

            foreach (var target in targets.Where(t => !t.KeepsFiles))
                results.Add(await CopyAsync(source, target, databases, ct));
        }
        catch (BackupException e) { error = e.Note; }
        catch (OperationCanceledException) { error = Note.Of("The backup was stopped."); }
        catch (Exception e) when (e is MySqlException or IOException or UnauthorizedAccessException)
        {
            error = Note.Of("The backup failed: {0}", e.Message);
        }
        finally
        {
            Cleanup(work);
        }

        var run = new BackupRun(started, error is null && results.All(r => r.Ok), manual, file, bytes, (int)watch.Elapsed.TotalSeconds,
            databaseCount, configCount, results, error);
        try
        {
            var history = (await GetHistoryAsync(CancellationToken.None)).ToList();
            history.Insert(0, run);
            await settings.SetAsync(HistoryKey, history.Take(HistoryLength).ToList(), CancellationToken.None);
            if (!run.Ok && host.GetService(typeof(IPushNotifier)) is IPushNotifier push)
                await push.NotifyAsync(FailedTopic, "Backup failed",
                    error is not null ? string.Format(CultureInfo.InvariantCulture, error.Text, error.Args.Cast<object>().ToArray())
                                      : string.Join(", ", results.Where(r => !r.Ok).Select(r => r.Target)), "/backup", CancellationToken.None);
        }
        catch (Exception) { /* the run itself is what matters */ }
        finally
        {
            Running = false;
            Stage   = null;
            _busy.Release();
            Changed?.Invoke();
        }
        return run;
    }

    private async Task<int> AddConfigsAsync(BackupArchive archive, CancellationToken ct)
    {
        var count = 0;
        foreach (var server in await servers.GetAsync(ct))
        {
            IReadOnlyList<ServerConfigFile> files;
            try { files = await configs.ListAsync(server.Slug, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { continue; }
            foreach (var file in files.Where(f => !f.FromDist).Take(200))
            {
                var name = $"{BackupArchive.ConfigFolder}{server.Slug}/{file.Path}";
                if (BackupArchive.SplitConfig(name) is null) continue;
                string text;
                try { text = await configs.ReadAsync(server.Slug, file.Path, ct); }
                catch (Exception e) when (e is not OperationCanceledException) { continue; }
                await archive.AddAsync(name, stream => stream.WriteAsync(ServerConfigText.Encode(text), ct).AsTask());
                count++;
            }
        }
        return count;
    }

    private async Task<TargetResult> SendAsync(BackupTarget target, string name, string file, CancellationToken ct)
    {
        try
        {
            var files = FileTarget(target, secrets.Get(SecretKey(target.Id)) ?? "");
            await files.UploadAsync(name, file, ct);
            // It is there: now the oldest ones may go
            var removed = 0;
            if (target.Keep > 0)
                foreach (var old in (await files.ListAsync(ct)).OrderByDescending(b => b.Name, StringComparer.Ordinal).Skip(target.Keep))
                {
                    await files.DeleteAsync(old.Name, ct);
                    removed++;
                }
            return new TargetResult(target.Name, true, removed > 0 ? Note.Of("Sent; {0} old backups removed.", removed) : Note.Of("Sent."));
        }
        catch (BackupException e) { return new TargetResult(target.Name, false, e.Note); }
        catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException)
        {
            return new TargetResult(target.Name, false, Note.Of("Sending failed: {0}", e.Message));
        }
    }

    private async Task<TargetResult> CopyAsync(MySqlConnection source, BackupTarget target, IReadOnlyList<string> databases, CancellationToken ct)
    {
        try
        {
            await using var other = await OpenOtherAsync(target, secrets.Get(SecretKey(target.Id)) ?? "", ct);
            await RefuseSameServerAsync(source, other, ct);
            long rows = 0;
            foreach (var database in databases)
            {
                var name = target.DatabasePrefix + database;
                if (!SqlDump.IsSafeName(name)) throw new BackupException("The database name {0} has characters that are not allowed.", name);
                Say("Copying the database {0} to {1}", database, target.Name);
                await new ConnectionSqlSink(other).WriteAsync($"CREATE DATABASE IF NOT EXISTS {SqlDump.Q(name)}", false, ct);
                await other.ChangeDatabaseAsync(name, ct);
                rows += (await SqlDump.DumpAsync(source, database, new ConnectionSqlSink(other), ct)).Rows;
            }
            return new TargetResult(target.Name, true, Note.Of("{0} databases copied ({1} rows).", databases.Count, rows));
        }
        catch (BackupException e) { return new TargetResult(target.Name, false, e.Note); }
        catch (MySqlException e) { return new TargetResult(target.Name, false, Note.Of("Copying failed: {0}", e.Message)); }
    }

    // -- Backups at a destination: list, check, restore, delete --------------------------------

    public async Task<IReadOnlyList<StoredBackup>> ListAsync(string targetId, CancellationToken ct = default)
    {
        var (_, files) = await FileTargetAsync(targetId, ct);
        return (await files.ListAsync(ct)).OrderByDescending(b => b.Name, StringComparer.Ordinal).ToList();
    }

    public async Task DeleteAsync(string targetId, string name, CancellationToken ct = default)
    {
        var (_, files) = await FileTargetAsync(targetId, ct);
        await files.DeleteAsync(BackupNames.Require(name), ct);
    }

    /// <summary>Fetches a backup and reads all of it: what it holds, and whether every part is as it was written.</summary>
    public Task<BackupContents> CheckAsync(string targetId, string name, string? passphrase, CancellationToken ct = default) =>
        WithBackupAsync(targetId, name, passphrase, (_, contents) => Task.FromResult(contents), ct);

    /// <summary>
    /// Fetches and checks a backup, then puts back the chosen databases (each is created when missing; its tables
    /// are replaced by the backup's) and, when asked, the configuration files of servers that are still installed.
    /// Refused while a game server runs, and for a backup with any damaged part.
    /// </summary>
    public Task<Note> RestoreAsync(
        string targetId, string name, string? passphrase, IReadOnlyCollection<string> databases, bool restoreConfigs, CancellationToken ct = default) =>
        WithBackupAsync(targetId, name, passphrase, async (zip, contents) =>
        {
            if (!contents.Intact) throw new BackupException("This backup is damaged: nothing was restored from it.");
            var wanted = contents.Databases.Where(d => databases.Contains(d.Name, StringComparer.Ordinal)).ToList();
            if (wanted.Count == 0 && !restoreConfigs) throw new BackupException("Nothing is chosen to restore.");

            if (host.GetService(typeof(IServerOrchestrator)) is IServerOrchestrator orchestrator
                && (await orchestrator.GetServersAsync(ct)).Any(s => s.IsActive))
                throw new BackupException("Stop the game servers first: a running server would write over what is restored.");

            if (wanted.Count > 0)
            {
                await using var conn = await OpenSourceAsync(ct);
                foreach (var database in wanted)
                {
                    Say("Restoring the database {0}", database.Name);
                    await new ConnectionSqlSink(conn).WriteAsync($"CREATE DATABASE IF NOT EXISTS {SqlDump.Q(database.Name)}", false, ct);
                    await conn.ChangeDatabaseAsync(database.Name, ct);
                    try
                    {
                        await BackupArchive.ReadAsync(zip, $"{BackupArchive.DatabaseFolder}{database.Name}.sql", stream => SqlScript.RunAsync(stream, conn, ct));
                    }
                    catch (MySqlException e)
                    {
                        throw new BackupException("Restoring the database {0} stopped: {1}", database.Name, e.Message);
                    }
                }
            }

            var files = 0;
            if (restoreConfigs)
            {
                Say("Restoring the configuration files");
                var installed = (await servers.GetAsync(ct)).Select(s => s.Slug).ToHashSet(StringComparer.Ordinal);
                foreach (var entry in contents.Configs)
                {
                    if (BackupArchive.SplitConfig(BackupArchive.ConfigFolder + entry.Name) is not { } config || !installed.Contains(config.Server)) continue;
                    var text = "";
                    await BackupArchive.ReadAsync(zip, BackupArchive.ConfigFolder + entry.Name, async stream =>
                    {
                        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false));
                        text = await reader.ReadToEndAsync(ct);
                    });
                    try
                    {
                        await configs.SaveAsync(config.Server, config.Path, text, ct);
                        files++;
                    }
                    catch (Exception e) when (e is not OperationCanceledException) { /* a file the host refuses stays as it is */ }
                }
            }
            return Note.Of("Restored {0} databases and {1} configuration files.", wanted.Count, files);
        }, ct);

    private async Task<TResult> WithBackupAsync<TResult>(
        string targetId, string name, string? passphrase, Func<string, BackupContents, Task<TResult>> use, CancellationToken ct)
    {
        if (!await _busy.WaitAsync(0, ct)) throw new BackupException("Another backup, check or restore is running. Try again when it is done.");
        Running = true;
        var work = WorkFolder();
        try
        {
            var (target, files) = await FileTargetAsync(targetId, ct);
            Say("Fetching {0} from {1}", name, target.Name);
            var fetched = Path.Combine(work, "fetched");
            await files.DownloadAsync(BackupNames.Require(name), fetched, ct);

            var zip = fetched;
            if (name.EndsWith(".tbk", StringComparison.Ordinal))
            {
                passphrase = string.IsNullOrEmpty(passphrase) ? secrets.Get(PassphraseKey) : passphrase;
                if (string.IsNullOrEmpty(passphrase)) throw new BackupException("This backup is encrypted: enter its passphrase.");
                Say("Decrypting the backup");
                zip = Path.Combine(work, "backup.zip");
                await BackupCrypto.DecryptAsync(fetched, zip, passphrase, ct);
                File.Delete(fetched);
            }
            Say("Checking the backup");
            var contents = await BackupArchive.CheckAsync(zip, ct);
            return await use(zip, contents);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException)
        {
            throw new BackupException("The backup could not be read: {0}", e.Message);
        }
        finally
        {
            Cleanup(work);
            Running = false;
            Stage   = null;
            _busy.Release();
            Changed?.Invoke();
        }
    }

    // -- Working files ----------------------------------------------------------------------

    private static string WorkRoot => Path.Combine(Path.GetTempPath(), "trion-backup");

    private static string WorkFolder()
    {
        // Left behind by a Trion that was stopped in the middle of a backup
        try
        {
            if (Directory.Exists(WorkRoot))
                foreach (var old in Directory.EnumerateDirectories(WorkRoot))
                    if (Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) Cleanup(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        var folder = Path.Combine(WorkRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return folder;
    }

    private static void Cleanup(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
