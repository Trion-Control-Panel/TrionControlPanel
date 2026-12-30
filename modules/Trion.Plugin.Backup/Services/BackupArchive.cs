using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Trion.Plugin.Backup.Services;

/// <summary>
/// A backup file: a zip with <c>databases/&lt;name&gt;.sql</c>, <c>configs/&lt;server&gt;/&lt;path&gt;</c> and, last,
/// <c>manifest.json</c> with the size and SHA-256 of every part. Checking a backup reads every part and compares
/// it with the manifest, so a damaged file is found before anything is restored from it.
/// </summary>
public sealed class BackupArchive : IAsyncDisposable
{
    public const string DatabaseFolder = "databases/", ConfigFolder = "configs/", ManifestName = "manifest.json";

    private sealed record ManifestEntry(string Name, long Size, string Sha256);
    private sealed record Manifest(int Format, DateTime Created, string Trion, List<ManifestEntry> Entries);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly FileStream _file;
    private readonly ZipArchive _zip;
    private readonly List<ManifestEntry> _entries = [];
    private readonly string _trionVersion;

    private BackupArchive(string path, string trionVersion)
    {
        _file = File.Create(path);
        _zip  = new ZipArchive(_file, ZipArchiveMode.Create, leaveOpen: true);
        _trionVersion = trionVersion;
    }

    public static BackupArchive Create(string path, string trionVersion) => new(path, trionVersion);

    public int Count => _entries.Count;

    /// <summary>Adds one part; <paramref name="write"/> fills it.</summary>
    public async Task AddAsync(string name, Func<Stream, Task> write)
    {
        var entry = _zip.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var hashed = new HashingStream(stream);
        await write(hashed);
        _entries.Add(new ManifestEntry(name, hashed.Count, hashed.Finish()));
    }

    public async ValueTask DisposeAsync()
    {
        var entry = _zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
        await using (var stream = entry.Open())
            await JsonSerializer.SerializeAsync(stream, new Manifest(1, DateTime.UtcNow, _trionVersion, _entries), Json);
        _zip.Dispose();
        await _file.DisposeAsync();
    }

    /// <summary>Reads the whole file and says what is in it and what is wrong with it. Never throws for a bad file.</summary>
    public static async Task<BackupContents> CheckAsync(string path, CancellationToken ct)
    {
        var problems = new List<Note>();
        var databases = new List<ArchiveEntry>();
        var configs   = new List<ArchiveEntry>();
        DateTime? created = null;
        var trion = "";
        try
        {
            await using var file = File.OpenRead(path);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);

            Manifest? manifest = null;
            if (zip.GetEntry(ManifestName) is { } manifestEntry)
            {
                await using var stream = manifestEntry.Open();
                manifest = await JsonSerializer.DeserializeAsync<Manifest>(stream, Json, ct);
            }
            if (manifest?.Entries is null)
                return new BackupContents(null, "", [], [], [Note.Of("The backup has no list of its contents: it is not a Trion backup, or it was cut short.")]);
            created = manifest.Created;
            trion   = manifest.Trion ?? "";

            var inZip = zip.Entries.Where(e => e.FullName != ManifestName).ToDictionary(e => e.FullName, StringComparer.Ordinal);
            foreach (var expected in manifest.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!inZip.Remove(expected.Name, out var entry))
                {
                    problems.Add(Note.Of("{0} is missing from the backup.", expected.Name));
                    continue;
                }
                long size;
                string hash;
                try
                {
                    await using var stream = entry.Open();
                    await using var hashed = new HashingStream(Stream.Null);
                    await stream.CopyToAsync(hashed, ct);
                    (size, hash) = (hashed.Count, hashed.Finish());
                }
                catch (InvalidDataException)
                {
                    problems.Add(Note.Of("{0} is damaged.", expected.Name));
                    continue;
                }
                if (size != expected.Size || !string.Equals(hash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add(Note.Of("{0} is damaged.", expected.Name));
                    continue;
                }
                if (expected.Name.StartsWith(DatabaseFolder, StringComparison.Ordinal) && expected.Name.EndsWith(".sql", StringComparison.Ordinal)
                    && SqlDump.IsSafeName(expected.Name[DatabaseFolder.Length..^4]))
                    databases.Add(new ArchiveEntry(expected.Name[DatabaseFolder.Length..^4], size));
                else if (expected.Name.StartsWith(ConfigFolder, StringComparison.Ordinal) && SplitConfig(expected.Name) is not null)
                    configs.Add(new ArchiveEntry(expected.Name[ConfigFolder.Length..], size));
                else
                    problems.Add(Note.Of("{0} does not belong in a Trion backup.", expected.Name));
            }
            foreach (var extra in inZip.Keys) problems.Add(Note.Of("{0} does not belong in a Trion backup.", extra));
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or EndOfStreamException)
        {
            problems.Add(Note.Of("The backup file is damaged: it cannot be opened."));
        }
        return new BackupContents(created, trion, databases, configs, problems);
    }

    /// <summary>Opens one part of a checked backup for reading.</summary>
    public static async Task ReadAsync(string path, string entryName, Func<Stream, Task> read)
    {
        await using var file = File.OpenRead(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = zip.GetEntry(entryName) ?? throw new BackupException("{0} is missing from the backup.", entryName);
        await using var stream = entry.Open();
        await read(stream);
    }

    /// <summary>"configs/server/etc/worldserver.conf" as (server, "etc/worldserver.conf"); null for anything else.</summary>
    public static (string Server, string Path)? SplitConfig(string entryName)
    {
        if (!entryName.StartsWith(ConfigFolder, StringComparison.Ordinal)) return null;
        var rest  = entryName[ConfigFolder.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash == rest.Length - 1) return null;
        var path = rest[(slash + 1)..];
        if (path.Contains('\\') || path.Split('/').Any(p => p is "" or "." or "..") || !path.EndsWith(".conf", StringComparison.OrdinalIgnoreCase)) return null;
        return (rest[..slash], path);
    }

    private sealed class HashingStream(Stream inner) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public long Count { get; private set; }
        public string Finish() => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            Count += buffer.Length;
            inner.Write(buffer);
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            _hash.AppendData(buffer.Span);
            Count += buffer.Length;
            await inner.WriteAsync(buffer, ct);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Count;
        public override long Position { get => Count; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
    }
}
