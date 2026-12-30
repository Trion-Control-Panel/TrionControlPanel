using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Trion.Core.Abstractions.Settings;

namespace Trion.Web.Services.Notifications;

/// <summary>Result of one push delivery. <see cref="Gone"/> means the browser unsubscribed.</summary>
public sealed record PushResult(bool Ok, bool Gone, string? Error);

/// <summary>
/// Sends Web Push messages: VAPID authentication (RFC 8292) and aes128gcm payload
/// encryption (RFC 8291), built on the framework's crypto so no extra package is needed.
/// The VAPID key pair is created on first use and kept in the platform secret store.
/// </summary>
public sealed class WebPushSender
{
    private const string SecretName = "web_push_vapid";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly ISecretStore _secrets;
    private readonly string       _subject;
    private readonly Lock         _keyLock = new();
    private VapidKeys?            _keys;

    private sealed record VapidKeys(string PublicKey, string PrivateKey);

    public WebPushSender(ISecretStore secrets, IConfiguration config)
    {
        _secrets = secrets;
        _subject = config["Notifications:VapidSubject"] is { Length: > 0 } s ? s : "https://github.com/Trion-Control-Panel/TrionControlPanel";
    }

    /// <summary>Base64url application server key the browser subscribes with.</summary>
    public string PublicKey => Keys().PublicKey;

    public async Task<PushResult> SendAsync(PushSubscription sub, string payload, CancellationToken ct = default)
    {
        byte[] body;
        try
        {
            body = Encrypt(WebEncoders.Base64UrlDecode(sub.P256dh), WebEncoders.Base64UrlDecode(sub.Auth),
                Encoding.UTF8.GetBytes(payload));
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            return new PushResult(false, true, "Invalid subscription keys");
        }

        var endpoint = new Uri(sub.Endpoint);
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        req.Content.Headers.ContentType = new("application/octet-stream");
        req.Content.Headers.ContentEncoding.Add("aes128gcm");
        req.Headers.TryAddWithoutValidation("TTL", "86400");
        req.Headers.TryAddWithoutValidation("Urgency", "high");
        req.Headers.TryAddWithoutValidation("Authorization",
            $"vapid t={VapidJwt(endpoint.GetLeftPart(UriPartial.Authority))}, k={PublicKey}");

        try
        {
            using var res = await Http.SendAsync(req, ct);
            if (res.IsSuccessStatusCode) return new PushResult(true, false, null);
            var gone = res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone;
            var text = await res.Content.ReadAsStringAsync(ct);
            return new PushResult(false, gone, $"{(int)res.StatusCode} {res.ReasonPhrase} {text}".Trim());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new PushResult(false, false, ex.Message);
        }
    }

    // -- RFC 8291 ---------------------------------------------------------------

    private static byte[] Encrypt(byte[] uaPublic, byte[] authSecret, byte[] plaintext)
    {
        if (uaPublic.Length != 65 || uaPublic[0] != 0x04 || authSecret.Length != 16)
            throw new ArgumentException("Bad subscription key length");

        using var ua = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q     = new ECPoint { X = uaPublic[1..33], Y = uaPublic[33..65] },
        });
        using var asKey = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var asParams = asKey.ExportParameters(false);
        byte[] asPublic = [0x04, .. asParams.Q.X!, .. asParams.Q.Y!];

        var ecdhSecret = asKey.DeriveRawSecretAgreement(ua.PublicKey);

        byte[] keyInfo = [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic];
        var ikm   = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdhSecret, 32, authSecret, keyInfo);
        var salt  = RandomNumberGenerator.GetBytes(16);
        var cek   = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());

        byte[] padded = [.. plaintext, 0x02]; // single, last record
        var cipher = new byte[padded.Length];
        var tag    = new byte[16];
        using (var gcm = new AesGcm(cek, 16))
            gcm.Encrypt(nonce, padded, cipher, tag);

        var rs = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rs, 4096);
        return [.. salt, .. rs, (byte)asPublic.Length, .. asPublic, .. cipher, .. tag];
    }

    // -- RFC 8292 ---------------------------------------------------------------

    private string VapidJwt(string audience)
    {
        var keys = Keys();
        var pub  = WebEncoders.Base64UrlDecode(keys.PublicKey);
        using var ecdsa = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D     = WebEncoders.Base64UrlDecode(keys.PrivateKey),
            Q     = new ECPoint { X = pub[1..33], Y = pub[33..65] },
        });

        var header = WebEncoders.Base64UrlEncode("""{"typ":"JWT","alg":"ES256"}"""u8.ToArray());
        var claims = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new
        {
            aud = audience,
            exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds(),
            sub = _subject,
        }));
        var signature = ecdsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{header}.{claims}.{WebEncoders.Base64UrlEncode(signature)}";
    }

    private VapidKeys Keys()
    {
        if (_keys is not null) return _keys;
        lock (_keyLock)
        {
            if (_keys is not null) return _keys;

            if (_secrets.GetSecret(SecretName) is { Length: > 0 } stored
                && JsonSerializer.Deserialize<VapidKeys>(stored) is { } existing)
                return _keys = existing;

            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var p = ecdsa.ExportParameters(true);
            var created = new VapidKeys(
                WebEncoders.Base64UrlEncode([0x04, .. p.Q.X!, .. p.Q.Y!]),
                WebEncoders.Base64UrlEncode(p.D!));
            _secrets.SetSecret(SecretName, JsonSerializer.Serialize(created));
            return _keys = created;
        }
    }
}
