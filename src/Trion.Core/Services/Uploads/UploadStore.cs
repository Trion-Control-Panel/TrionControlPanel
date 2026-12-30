using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Trion.Core.Setup;

namespace Trion.Core.Services.Uploads;

/// <summary>
/// Large files the browser sends in pieces (a zipped WoW client is 15 GB and more: too much for one request or
/// for Blazor's own file upload over the circuit). An upload is created with its name and size, then filled
/// piece by piece in order (<see cref="AppendAsync"/>), each piece at the offset the file has reached, so a
/// piece sent twice after a network error does no harm. Complete, it is <c>uploads/incoming/&lt;id&gt;.zip</c>
/// in Trion's data folder, until the service it was meant for takes it (<see cref="TakeAsync"/>). Unfinished
/// uploads older than two days are deleted.
/// </summary>
public sealed partial class UploadStore
{
    public const long MaxSize  = 64L << 30;   // 64 GB
    public const int  MaxPiece = 16 << 20;    // what the browser sends at once

    private sealed record Meta(string Name, long Size, DateTimeOffset CreatedAt);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public static string Incoming => TrionPaths.Data("uploads", "incoming");

    /// <summary>Starts an upload of a .zip of <paramref name="size"/> bytes; its id.</summary>
    public async Task<string> CreateAsync(string name, long size, CancellationToken ct = default)
    {
        name = Path.GetFileName(name ?? "").Trim();
        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || name.Length > 200)
            throw new InvalidOperationException("Only .zip files can be uploaded.");
        if (size is <= 0 or > MaxSize) throw new InvalidOperationException("The file is empty or larger than 64 GB.");
        Directory.CreateDirectory(Incoming);
        CleanUp();
        var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Incoming))!).AvailableFreeSpace;
        if (free < size + (2L << 30))
            throw new InvalidOperationException($"Not enough free disk space: the file needs {size >> 20} MB and 2 GB to spare.");

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await File.WriteAllTextAsync(MetaPath(id), JsonSerializer.Serialize(new Meta(name, size, DateTimeOffset.UtcNow)), ct);
        await File.WriteAllBytesAsync(PartPath(id), [], ct);
        return id;
    }

    /// <summary>
    /// Writes a piece at <paramref name="offset"/>, which must be what the file holds so far (else nothing is
    /// written and the caller resends from what it returns); the bytes received. The last piece completes it.
    /// </summary>
    public async Task<(bool Accepted, long Received)> AppendAsync(string id, long offset, Stream body, CancellationToken ct = default)
    {
        var meta = await ReadMetaAsync(id, ct) ?? throw new InvalidOperationException("No such upload.");
        var gate = _locks.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(DonePath(id))) return (offset == meta.Size, meta.Size);
            var part = new FileInfo(PartPath(id));
            if (!part.Exists) throw new InvalidOperationException("No such upload.");
            if (offset != part.Length) return (false, part.Length);

            await using (var file = new FileStream(part.FullName, FileMode.Append, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
            {
                var buffer = new byte[1 << 20];
                long written = 0;
                int n;
                while ((n = await body.ReadAsync(buffer, ct)) > 0)
                {
                    written += n;
                    if (written > MaxPiece || offset + written > meta.Size)
                        throw new InvalidOperationException("The piece is larger than the upload allows.");
                    await file.WriteAsync(buffer.AsMemory(0, n), ct);
                }
            }
            var received = new FileInfo(part.FullName).Length;
            if (received == meta.Size) File.Move(part.FullName, DonePath(id));
            return (true, received);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A complete upload's file and original name (for the service it was meant for to move away); null if there is none.</summary>
    public async Task<(string Path, string Name)?> TakeAsync(string id, CancellationToken ct = default) =>
        await ReadMetaAsync(id, ct) is { } meta && File.Exists(DonePath(id)) ? (DonePath(id), meta.Name) : null;

    /// <summary>Forgets an upload (its file too, while it is still here).</summary>
    public void Delete(string id)
    {
        if (!IsId(id)) return;
        foreach (var p in new[] { PartPath(id), DonePath(id), MetaPath(id) })
            try { File.Delete(p); } catch (IOException) { }
        _locks.TryRemove(id, out _);
    }

    public static bool IsId(string? id) => id is not null && Id().IsMatch(id);

    private async Task<Meta?> ReadMetaAsync(string id, CancellationToken ct)
    {
        if (!IsId(id) || !File.Exists(MetaPath(id))) return null;
        return JsonSerializer.Deserialize<Meta>(await File.ReadAllTextAsync(MetaPath(id), ct));
    }

    // Unfinished or untaken uploads older than two days
    private void CleanUp()
    {
        foreach (var meta in Directory.EnumerateFiles(Incoming, "*.json"))
        {
            if (File.GetLastWriteTimeUtc(meta) > DateTime.UtcNow.AddDays(-2)) continue;
            var id = Path.GetFileNameWithoutExtension(meta);
            if (IsId(id) && File.GetLastWriteTimeUtc(File.Exists(PartPath(id)) ? PartPath(id) : meta) < DateTime.UtcNow.AddDays(-2))
                Delete(id);
        }
    }

    private static string MetaPath(string id) => Path.Combine(Incoming, id + ".json");
    private static string PartPath(string id) => Path.Combine(Incoming, id + ".part");
    private static string DonePath(string id) => Path.Combine(Incoming, id + ".zip");

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex Id();
}
