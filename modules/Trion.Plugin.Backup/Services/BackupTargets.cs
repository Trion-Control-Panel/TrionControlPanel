using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Trion.Plugin.Backup.Services;

/// <summary>A destination that keeps backup files.</summary>
public interface IFileTarget
{
    /// <summary>Reaches the destination and reads its list; throws with the reason when it cannot.</summary>
    Task TestAsync(CancellationToken ct);
    Task UploadAsync(string name, string file, CancellationToken ct);
    Task<IReadOnlyList<StoredBackup>> ListAsync(CancellationToken ct);
    Task DownloadAsync(string name, string toFile, CancellationToken ct);
    Task DeleteAsync(string name, CancellationToken ct);
}

public static partial class BackupNames
{
    /// <summary>"trion-backup-20270131-040000.zip" (or .tbk when encrypted); the time is UTC, so names sort by age.</summary>
    public static string New(DateTime utc, bool encrypted) =>
        $"trion-backup-{utc:yyyyMMdd-HHmmss}.{(encrypted ? "tbk" : "zip")}";

    /// <summary>Only Trion's own backup files are listed, fetched or deleted at a destination, whatever else lies there.</summary>
    public static bool IsBackup(string? name) => name is not null && Pattern().IsMatch(name);

    public static string Require(string name) =>
        IsBackup(name) ? name : throw new BackupException("{0} is not the name of a Trion backup.", name);

    [GeneratedRegex(@"^trion-backup-\d{8}-\d{6}\.(zip|tbk)$")]
    private static partial Regex Pattern();
}

public static class Transport
{
    public static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// An address a backup may be sent to: https, or plain http only to this machine or an address of a private
    /// network (a NAS or MinIO at home), never across the internet.
    /// </summary>
    public static Uri Check(string? address)
    {
        if (!Uri.TryCreate((address ?? "").Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0)
            throw new BackupException("Enter the address as https://host/...");
        if (uri.Scheme == "https") return uri;
        var local = uri.IsLoopback || (IPAddress.TryParse(uri.Host, out var ip) && IsPrivate(ip));
        return local ? uri : throw new BackupException("Use https: plain http is allowed only to this machine or an address of your own network (like 192.168.1.10).");
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
    }

    public static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string what, CancellationToken ct, params HttpStatusCode[] alsoFine)
    {
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e)
        {
            throw new BackupException("{0}: the server could not be reached ({1}).", what, e.Message);
        }
        if (response.IsSuccessStatusCode || alsoFine.Contains(response.StatusCode)) return response;
        var status = (int)response.StatusCode;
        var body   = "";
        try { body = await response.Content.ReadAsStringAsync(ct); } catch (Exception) { }
        response.Dispose();
        var code = Regex.Match(body, "<Code>([^<]{1,80})</Code>").Groups[1].Value;
        throw status is 401 or 403
            ? new BackupException("{0}: the server refused the login ({1}).", what, code.Length > 0 ? code : status.ToString(CultureInfo.InvariantCulture))
            : new BackupException("{0}: the server answered {1}.", what, code.Length > 0 ? $"{status} {code}" : status.ToString(CultureInfo.InvariantCulture));
    }
}

/// <summary>A folder on this machine, or a network drive mounted on it.</summary>
public sealed class FolderTarget(BackupTarget target) : IFileTarget
{
    private string Root => Path.IsPathFullyQualified(target.Path.Trim())
        ? Path.GetFullPath(target.Path.Trim())
        : throw new BackupException("Enter the folder as a full path.");

    public Task TestAsync(CancellationToken ct) => Guard(() =>
    {
        Directory.CreateDirectory(Root);
        var probe = Path.Combine(Root, ".trion-backup-test");
        File.WriteAllText(probe, "");
        File.Delete(probe);
    });

    public Task UploadAsync(string name, string file, CancellationToken ct) => Guard(() =>
    {
        Directory.CreateDirectory(Root);
        var part = Path.Combine(Root, BackupNames.Require(name) + ".part");
        File.Copy(file, part, overwrite: true);
        File.Move(part, Path.Combine(Root, name), overwrite: true);
    });

    public Task<IReadOnlyList<StoredBackup>> ListAsync(CancellationToken ct) => Guard<IReadOnlyList<StoredBackup>>(() =>
        !Directory.Exists(Root) ? [] : new DirectoryInfo(Root).EnumerateFiles("trion-backup-*")
            .Where(f => BackupNames.IsBackup(f.Name)).Select(f => new StoredBackup(f.Name, f.Length, f.LastWriteTimeUtc)).ToList());

    public Task DownloadAsync(string name, string toFile, CancellationToken ct) =>
        Guard(() => File.Copy(Path.Combine(Root, BackupNames.Require(name)), toFile, overwrite: true));

    public Task DeleteAsync(string name, CancellationToken ct) => Guard(() => File.Delete(Path.Combine(Root, BackupNames.Require(name))));

    private static Task Guard(Action work) => Guard<object?>(() => { work(); return null; });

    private static Task<T> Guard<T>(Func<T> work) => Task.Run(() =>
    {
        try { return work(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            throw new BackupException("The folder cannot be used: {0}", e.Message);
        }
    });
}

/// <summary>A WebDAV folder: Nextcloud, most NAS systems, a storage box.</summary>
public sealed class WebDavTarget(BackupTarget target, string password) : IFileTarget
{
    private const string What = "WebDAV";
    private static readonly XNamespace Dav = "DAV:";

    private Uri Folder
    {
        get
        {
            var uri = Transport.Check(target.Url);
            return uri.AbsoluteUri.EndsWith('/') ? uri : new Uri(uri.AbsoluteUri + "/");
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string? name = null)
    {
        var request = new HttpRequestMessage(method, name is null ? Folder : new Uri(Folder, Uri.EscapeDataString(BackupNames.Require(name))));
        if (target.User.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{target.User}:{password}")));
        return request;
    }

    public async Task TestAsync(CancellationToken ct)
    {
        using var made = await Transport.SendAsync(Request(new HttpMethod("MKCOL")), What, ct, HttpStatusCode.MethodNotAllowed, HttpStatusCode.Conflict);
        await ListAsync(ct);
    }

    public async Task UploadAsync(string name, string file, CancellationToken ct)
    {
        using (await Transport.SendAsync(Request(new HttpMethod("MKCOL")), What, ct, HttpStatusCode.MethodNotAllowed, HttpStatusCode.Conflict)) { }
        await using var stream = File.OpenRead(file);
        var request = Request(HttpMethod.Put, name);
        request.Content = new StreamContent(stream);
        request.Content.Headers.ContentType   = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = stream.Length;
        using var response = await Transport.SendAsync(request, What, ct);
    }

    public async Task<IReadOnlyList<StoredBackup>> ListAsync(CancellationToken ct)
    {
        var request = Request(new HttpMethod("PROPFIND"));
        request.Headers.Add("Depth", "1");
        request.Content = new StringContent(
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>",
            Encoding.UTF8, "application/xml");
        using var response = await Transport.SendAsync(request, What, ct);
        XDocument xml;
        try { xml = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)); }
        catch (System.Xml.XmlException) { throw new BackupException("{0}: the server's answer is not a WebDAV listing.", What); }

        var found = new List<StoredBackup>();
        foreach (var item in xml.Descendants(Dav + "response"))
        {
            var href = item.Element(Dav + "href")?.Value ?? "";
            var name = Uri.UnescapeDataString(href.TrimEnd('/').Split('/').LastOrDefault() ?? "");
            if (!BackupNames.IsBackup(name)) continue;
            long.TryParse(item.Descendants(Dav + "getcontentlength").FirstOrDefault()?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
            DateTime? modified = DateTime.TryParse(item.Descendants(Dav + "getlastmodified").FirstOrDefault()?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            found.Add(new StoredBackup(name, size, modified));
        }
        return found;
    }

    public async Task DownloadAsync(string name, string toFile, CancellationToken ct)
    {
        using var response = await Transport.SendAsync(Request(HttpMethod.Get, name), What, ct);
        await using var file = File.Create(toFile);
        await response.Content.CopyToAsync(file, ct);
    }

    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        using var response = await Transport.SendAsync(Request(HttpMethod.Delete, name), What, ct, HttpStatusCode.NotFound);
    }
}

/// <summary>
/// A bucket of Amazon S3 or of anything that speaks its protocol (MinIO, Backblaze B2, Wasabi, Cloudflare R2,
/// Hetzner, a storage of your own). Requests are signed with AWS Signature Version 4 here, with the framework's
/// crypto only; a large file goes up in pieces of 16 MiB.
/// </summary>
public sealed class S3Target(BackupTarget target, string secretKey) : IFileTarget
{
    private const string What = "S3";
    private const int PartBytes = 16 * 1024 * 1024;
    private static readonly string EmptyHash = Hex(SHA256.HashData([]));

    private string Region => target.Region.Trim().Length > 0 ? target.Region.Trim() : "us-east-1";

    private string Key(string name)
    {
        var prefix = target.Prefix.Trim().Trim('/');
        return prefix.Length == 0 ? BackupNames.Require(name) : $"{prefix}/{BackupNames.Require(name)}";
    }

    // The bucket's address without a key, and the path the bucket itself has in it
    private (Uri Base, string BucketPath) Bucket()
    {
        var bucket = target.Bucket.Trim();
        if (!Regex.IsMatch(bucket, @"^[a-z0-9][a-z0-9.\-]{1,61}[a-z0-9]$")) throw new BackupException("Enter the bucket's name (lower-case letters, digits, dots and hyphens).");
        if (target.Endpoint.Trim().Length == 0) return (new Uri($"https://{bucket}.s3.{Region}.amazonaws.com"), "");
        var endpoint = Transport.Check(target.Endpoint);
        var root     = new Uri(endpoint.GetLeftPart(UriPartial.Authority));
        return target.PathStyle
            ? (root, "/" + bucket)
            : (new Uri($"{root.Scheme}://{bucket}.{root.Authority}"), "");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string? key, SortedDictionary<string, string>? query, byte[]? body, CancellationToken ct, params HttpStatusCode[] alsoFine)
    {
        if (target.AccessKey.Trim().Length == 0 || secretKey.Length == 0) throw new BackupException("Enter the access key and the secret key.");
        var (root, bucketPath) = Bucket();
        var path  = bucketPath + (key is null ? "" : "/" + string.Join('/', key.Split('/').Select(Encode)));
        if (path.Length == 0) path = "/";
        query ??= new SortedDictionary<string, string>(StringComparer.Ordinal);
        var queryText = string.Join('&', query.Select(q => $"{Encode(q.Key)}={Encode(q.Value)}"));
        var uri  = new Uri(root, path + (queryText.Length > 0 ? "?" + queryText : ""));
        var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

        var now     = DateTime.UtcNow;
        var stamp   = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var day     = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var hash    = body is null ? EmptyHash : Hex(SHA256.HashData(body));
        const string signed = "host;x-amz-content-sha256;x-amz-date";
        var canonical = $"{method.Method}\n{path}\n{queryText}\nhost:{host}\nx-amz-content-sha256:{hash}\nx-amz-date:{stamp}\n\n{signed}\n{hash}";
        var scope     = $"{day}/{Region}/s3/aws4_request";
        var toSign    = $"AWS4-HMAC-SHA256\n{stamp}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}";
        var signingKey = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), day), Region), "s3"), "aws4_request");
        var signature  = Hex(Hmac(signingKey, toSign));

        var request = new HttpRequestMessage(method, uri);
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", hash);
        request.Headers.TryAddWithoutValidation("x-amz-date", stamp);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={target.AccessKey.Trim()}/{scope}, SignedHeaders={signed}, Signature={signature}");
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }
        return await Transport.SendAsync(request, What, ct, alsoFine);
    }

    public async Task TestAsync(CancellationToken ct) => await ListAsync(ct);

    public async Task UploadAsync(string name, string file, CancellationToken ct)
    {
        var key = Key(name);
        await using var stream = File.OpenRead(file);
        if (stream.Length <= PartBytes)
        {
            var all = new byte[stream.Length];
            await stream.ReadExactlyAsync(all, ct);
            using var put = await SendAsync(HttpMethod.Put, key, null, all, ct);
            return;
        }

        // More pieces than S3 takes (10,000): larger pieces
        var partBytes = (int)Math.Min(int.MaxValue / 2, Math.Max(PartBytes, stream.Length / 9000 + 1));
        string uploadId;
        using (var started = await SendAsync(HttpMethod.Post, key, new(StringComparer.Ordinal) { ["uploads"] = "" }, [], ct))
            uploadId = Xml(await started.Content.ReadAsStringAsync(ct)).Descendants().FirstOrDefault(e => e.Name.LocalName == "UploadId")?.Value
                ?? throw new BackupException("{0}: the server did not start the upload.", What);
        try
        {
            var tags   = new List<string>();
            var buffer = new byte[partBytes];
            for (var number = 1; ; number++)
            {
                var read = await stream.ReadAtLeastAsync(buffer, partBytes, throwOnEndOfStream: false, ct);
                if (read == 0) break;
                using var part = await SendAsync(HttpMethod.Put, key,
                    new(StringComparer.Ordinal) { ["partNumber"] = number.ToString(CultureInfo.InvariantCulture), ["uploadId"] = uploadId },
                    read == partBytes ? buffer : buffer[..read], ct);
                tags.Add(part.Headers.ETag?.Tag ?? throw new BackupException("{0}: the server did not confirm a piece of the upload.", What));
                if (read < partBytes) break;
            }
            var list = new StringBuilder("<CompleteMultipartUpload>");
            for (var i = 0; i < tags.Count; i++)
                list.Append(CultureInfo.InvariantCulture, $"<Part><PartNumber>{i + 1}</PartNumber><ETag>{System.Security.SecurityElement.Escape(tags[i])}</ETag></Part>");
            list.Append("</CompleteMultipartUpload>");
            using var done = await SendAsync(HttpMethod.Post, key, new(StringComparer.Ordinal) { ["uploadId"] = uploadId }, Encoding.UTF8.GetBytes(list.ToString()), ct);
            // S3 can answer 200 and still report an error in the body
            if ((await done.Content.ReadAsStringAsync(ct)).Contains("<Error>", StringComparison.Ordinal))
                throw new BackupException("{0}: the server could not put the upload together.", What);
        }
        catch
        {
            try { using var aborted = await SendAsync(HttpMethod.Delete, key, new(StringComparer.Ordinal) { ["uploadId"] = uploadId }, null, CancellationToken.None, HttpStatusCode.NotFound); }
            catch (BackupException) { }
            throw;
        }
    }

    public async Task<IReadOnlyList<StoredBackup>> ListAsync(CancellationToken ct)
    {
        var prefix = target.Prefix.Trim().Trim('/');
        prefix = (prefix.Length == 0 ? "" : prefix + "/") + "trion-backup-";
        var found = new List<StoredBackup>();
        string? next = null;
        for (var page = 0; page < 50; page++)
        {
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2", ["prefix"] = prefix };
            if (next is not null) query["continuation-token"] = next;
            using var response = await SendAsync(HttpMethod.Get, null, query, null, ct);
            var xml = Xml(await response.Content.ReadAsStringAsync(ct));
            foreach (var item in xml.Descendants().Where(e => e.Name.LocalName == "Contents"))
            {
                string? Value(string n) => item.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value;
                var name = (Value("Key") ?? "").Split('/').Last();
                if (!BackupNames.IsBackup(name) || Value("Key") != Key(name)) continue;
                long.TryParse(Value("Size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var size);
                DateTime? modified = DateTime.TryParse(Value("LastModified"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : null;
                found.Add(new StoredBackup(name, size, modified));
            }
            next = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
            if (string.IsNullOrEmpty(next)) break;
        }
        return found;
    }

    public async Task DownloadAsync(string name, string toFile, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, Key(name), null, null, ct);
        await using var file = File.Create(toFile);
        await response.Content.CopyToAsync(file, ct);
    }

    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, Key(name), null, null, ct, HttpStatusCode.NotFound);
    }

    private static XDocument Xml(string text)
    {
        try { return XDocument.Parse(text); }
        catch (System.Xml.XmlException) { throw new BackupException("{0}: the server's answer is not what an S3 storage sends.", What); }
    }

    // RFC 3986: everything but letters, digits and - _ . ~ as %XX
    private static string Encode(string text)
    {
        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                encoded.Append((char)b);
            else
                encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return encoded.ToString();
    }

    private static byte[] Hmac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
