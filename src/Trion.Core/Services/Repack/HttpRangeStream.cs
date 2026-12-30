namespace Trion.Core.Services.Repack;

/// <summary>
/// A file at an https address read in pieces (HTTP Range), as a seekable stream: a zip in storage can then be
/// opened where it lies and single files taken out of it without downloading the rest. Pieces of
/// <see cref="BlockSize"/> are fetched as they are read and a few are kept, so reading one file after another in
/// the order they lie costs one request per piece. Reads are synchronous (ZipArchive's are): use it off the
/// request thread.
/// </summary>
public sealed class HttpRangeStream : Stream
{
    // Small enough that a config file of a few KB does not cost megabytes, large enough that a program of
    // 100 MB is a hundred requests, not thousands
    public const int BlockSize = 1 << 20;
    private const int KeptBlocks = 8;

    private readonly HttpClient _http;
    private readonly Uri _url;
    private readonly CancellationToken _ct;
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly Queue<long> _order = new();
    private long _position;

    private HttpRangeStream(HttpClient http, Uri url, long length, CancellationToken ct)
    {
        (_http, _url, Length, _ct) = (http, url, length, ct);
    }

    /// <summary>Bytes fetched so far: what the repair really cost.</summary>
    public long BytesFetched { get; private set; }

    /// <summary>Called after each fetched piece with <see cref="BytesFetched"/>.</summary>
    public Action<long>? Fetched { get; set; }

    /// <summary>
    /// Opens <paramref name="url"/> when its server answers a range request with that range (206 and the file's
    /// size); null when it does not, and the caller downloads the whole file instead.
    /// </summary>
    public static async Task<HttpRangeStream?> OpenAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // Two bytes, not one: storage nodes before 1.1.1 took "0-0" for the whole file
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent) return null;
        return response.Content.Headers.ContentRange is { HasLength: true, Length: > 0 } range
            ? new HttpRangeStream(http, url, range.Length.Value, ct)
            : null;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }
    public override long Position { get => _position; set => _position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= Length || buffer.Length == 0) return 0;
        var index = _position / BlockSize;
        var block = Block(index);
        var at    = (int)(_position - index * BlockSize);
        var n     = Math.Min(buffer.Length, block.Length - at);
        if (n <= 0) return 0;
        block.AsSpan(at, n).CopyTo(buffer);
        _position += n;
        return n;
    }

    private byte[] Block(long index)
    {
        if (_blocks.TryGetValue(index, out var have)) return have;
        var from = index * BlockSize;
        var to   = Math.Min(from + BlockSize, Length) - 1;

        using var request = new HttpRequestMessage(HttpMethod.Get, _url);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
        using var response = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _ct).GetAwaiter().GetResult();
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new IOException($"The download server answered {(int)response.StatusCode} to a request for a part of the file.");
        var data = new byte[to - from + 1];
        using (var body = response.Content.ReadAsStream(_ct))
            body.ReadExactly(data);

        if (_order.Count >= KeptBlocks) _blocks.Remove(_order.Dequeue());
        _blocks[index] = data;
        _order.Enqueue(index);
        BytesFetched += data.Length;
        Fetched?.Invoke(BytesFetched);
        return data;
    }

    public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
    {
        SeekOrigin.Begin   => offset,
        SeekOrigin.Current => _position + offset,
        _                  => Length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
