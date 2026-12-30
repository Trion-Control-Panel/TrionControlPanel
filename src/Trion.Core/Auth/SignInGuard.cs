using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Trion.Core.Auth;

/// <summary>
/// Failed sign-ins per address, next to the per-account lockout in <see cref="EmulatorAuthService"/>:
/// an address that fails too often within a window is refused for a while, whatever names it
/// tries. Every failure from a real address is also written to <c>signin.log</c>, one line each,
/// so fail2ban (the Fail2ban module's "Trion sign-in" jail) can ban it at the firewall:
/// <code>2026-10-31 14:05:09 Trion sign-in failed from 203.0.113.7 user "admin"</code>
/// The address comes before the name, which is cut down to safe characters, so a name can never
/// make the line read as another address. Kept in memory: a restart forgets the counts.
/// Loopback is logged but never blocked: behind a reverse proxy (or LXD's proxy device) every
/// visitor arrives from 127.0.0.1, and blocking it would lock everyone out; the per-account
/// lockout still applies there.
/// </summary>
public sealed class SignInGuard
{
    private const long MaxLogBytes = 5 * 1024 * 1024;

    private readonly ConcurrentDictionary<string, Entry> _addresses = new();
    private readonly object _write = new();

    /// <param name="logPath">Where the fail2ban lines go; null writes none.</param>
    public SignInGuard(string? logPath)
    {
        LogPath = logPath;
    }

    /// <summary>The file fail2ban reads; null when nothing is written.</summary>
    public string? LogPath { get; }

    /// <summary>How long <paramref name="ip"/> is still refused, or null when it may try.</summary>
    public TimeSpan? BlockedFor(string ip, EmulatorAuthOptions opts)
    {
        if (Key(ip) is not { } key || IsLoopback(key) || !_addresses.TryGetValue(key, out var e)) return null;
        lock (e)
        {
            var left = e.BlockedUntil - DateTimeOffset.UtcNow;
            return left > TimeSpan.Zero ? left : null;
        }
    }

    /// <summary>Counts a failure from <paramref name="ip"/> and writes its log line. True when the address is now blocked.</summary>
    public bool RecordFailure(string ip, string username, EmulatorAuthOptions opts)
    {
        if (Key(ip) is not { } key) return false;
        WriteLine(key, username);
        if (IsLoopback(key)) return false;

        var now = DateTimeOffset.UtcNow;
        var e   = _addresses.GetOrAdd(key, _ => new Entry());
        bool blocked;
        lock (e)
        {
            // Already refused: only the log line, so fail2ban still sees it
            if (e.BlockedUntil > now) return true;
            e.Failures.Enqueue(now);
            while (e.Failures.TryPeek(out var t) && now - t > opts.AddressWindow) e.Failures.Dequeue();
            blocked = e.Failures.Count >= opts.MaxFailedPerAddress;
            if (blocked)
            {
                e.BlockedUntil = now.Add(opts.AddressLockoutDuration);
                e.Failures.Clear();
            }
        }
        if (_addresses.Count > 10_000) Prune(now, opts);
        return blocked;
    }

    /// <summary>A successful sign-in from <paramref name="ip"/> clears its count.</summary>
    public void RecordSuccess(string ip)
    {
        if (Key(ip) is { } key) _addresses.TryRemove(key, out _);
    }

    /// <summary>The address in its normal form; null for none ("", "internal", "unknown").</summary>
    private static string? Key(string ip)
    {
        if (!IPAddress.TryParse(ip, out var a)) return null;
        return (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();
    }

    private static bool IsLoopback(string key) => IPAddress.IsLoopback(IPAddress.Parse(key));

    /// <summary>What may stand in the log for a name: letters, digits and . _ @ -, up to 32.</summary>
    public static string SafeName(string username)
    {
        var sb = new StringBuilder();
        foreach (var c in username)
        {
            if (sb.Length == 32) break;
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '@' or '-' ? c : '?');
        }
        return sb.ToString();
    }

    /// <summary>The line fail2ban's filter reads (local time, as fail2ban expects without a zone).</summary>
    public static string FormatLine(DateTime local, string ip, string username) =>
        $"{local:yyyy-MM-dd HH:mm:ss} Trion sign-in failed from {ip} user \"{SafeName(username)}\"";

    private void WriteLine(string ip, string username)
    {
        if (LogPath is null) return;
        try
        {
            lock (_write)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                // Kept small: one older file next to it
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                    File.Move(LogPath, LogPath + ".1", overwrite: true);
                File.AppendAllText(LogPath, FormatLine(DateTime.Now, ip, username) + "\n");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A sign-in never fails because its log line could not be written
        }
    }

    /// <summary>Creates the log file if it is missing, so fail2ban finds it before the first failure.</summary>
    public void EnsureLogFile()
    {
        if (LogPath is null) return;
        try
        {
            lock (_write)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                if (!File.Exists(LogPath)) File.WriteAllText(LogPath, "");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Prune(DateTimeOffset now, EmulatorAuthOptions opts)
    {
        foreach (var (key, e) in _addresses)
            lock (e)
                if (e.BlockedUntil <= now && (!e.Failures.TryPeek(out var t) || now - t > opts.AddressWindow))
                    _addresses.TryRemove(key, out _);
    }

    private sealed class Entry
    {
        public readonly Queue<DateTimeOffset> Failures = new();
        public DateTimeOffset BlockedUntil;
    }
}
