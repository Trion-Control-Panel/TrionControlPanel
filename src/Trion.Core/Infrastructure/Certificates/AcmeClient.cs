using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Trion.Core.Infrastructure.Certificates;

/// <summary>
/// A small ACME v2 (RFC 8555) client for Let's Encrypt, using framework crypto only:
/// ES256 account key, HTTP-01 challenges. The caller decides where challenge files go
/// (<paramref name="writeChallenge"/>): the web server must serve them at
/// http://&lt;domain&gt;/.well-known/acme-challenge/&lt;token&gt;.
/// </summary>
public sealed class AcmeClient : IDisposable
{
    public const string Production = "https://acme-v02.api.letsencrypt.org/directory";
    public const string Staging    = "https://acme-staging-v02.api.letsencrypt.org/directory";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ECDsa      _accountKey;
    private readonly string     _directoryUrl;
    private JsonObject?         _directory;
    private string?             _nonce;
    private string?             _kid;

    /// <param name="accountKey">The ACME account key (P-256). Keep it to renew under the same account.</param>
    public AcmeClient(ECDsa accountKey, bool staging)
    {
        _accountKey   = accountKey;
        _directoryUrl = staging ? Staging : Production;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TrionControlPanel/1.0");
    }

    /// <summary>
    /// Registers (or finds) the account, proves control of every domain and returns the
    /// issued certificate chain (PEM) for <paramref name="certificateKey"/>.
    /// </summary>
    public async Task<string> IssueAsync(
        IReadOnlyList<string> domains, string email, RSA certificateKey,
        Func<string, string, Task> writeChallenge, Func<string, Task> removeChallenge,
        IProgress<string>? progress, CancellationToken ct)
    {
        _directory = JsonNode.Parse(await _http.GetStringAsync(_directoryUrl, ct))!.AsObject();

        progress?.Report("Registering with Let's Encrypt...");
        var account = await PostAsync(Url("newAccount"), new JsonObject
        {
            ["termsOfServiceAgreed"] = true,
            ["contact"]              = new JsonArray($"mailto:{email}"),
        }, useJwk: true, ct);
        _kid = account.Location ?? throw new InvalidOperationException("Let's Encrypt did not return an account URL.");

        progress?.Report("Ordering the certificate...");
        var order = await PostAsync(Url("newOrder"), new JsonObject
        {
            ["identifiers"] = new JsonArray(domains.Select(d => (JsonNode)new JsonObject { ["type"] = "dns", ["value"] = d }).ToArray()),
        }, useJwk: false, ct);
        var orderUrl = order.Location ?? throw new InvalidOperationException("Let's Encrypt did not return an order URL.");

        var tokens = new List<string>();
        try
        {
            foreach (var authzUrl in order.Body["authorizations"]!.AsArray().Select(a => a!.GetValue<string>()))
            {
                var authz  = (await PostAsync(authzUrl, null, useJwk: false, ct)).Body;
                var domain = authz["identifier"]?["value"]?.GetValue<string>() ?? "?";
                if (authz["status"]?.GetValue<string>() == "valid") continue;

                var challenge = authz["challenges"]!.AsArray()
                    .FirstOrDefault(c => c!["type"]?.GetValue<string>() == "http-01")
                    ?? throw new InvalidOperationException($"Let's Encrypt offered no HTTP challenge for {domain}.");
                var token = challenge["token"]!.GetValue<string>();
                if (!System.Text.RegularExpressions.Regex.IsMatch(token, "^[A-Za-z0-9_-]+$"))
                    throw new InvalidOperationException("Unexpected challenge token.");

                await writeChallenge(token, $"{token}.{Thumbprint()}");
                tokens.Add(token);

                progress?.Report($"Checking that {domain} points to this server...");
                await PostAsync(challenge["url"]!.GetValue<string>(), new JsonObject(), useJwk: false, ct);
                await PollAsync(authzUrl, "authorization for " + domain, ct);
            }

            progress?.Report("Requesting the certificate...");
            var csr = new CertificateRequest($"CN={domains[0]}", certificateKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            foreach (var d in domains) san.AddDnsName(d);
            csr.CertificateExtensions.Add(san.Build());

            await PostAsync(order.Body["finalize"]!.GetValue<string>(),
                new JsonObject { ["csr"] = B64(csr.CreateSigningRequest()) }, useJwk: false, ct);
            var done = await PollAsync(orderUrl, "certificate order", ct);

            var certUrl = done["certificate"]?.GetValue<string>()
                ?? throw new InvalidOperationException("Let's Encrypt did not return the certificate.");
            var pem = await PostAsGetTextAsync(certUrl, ct);
            if (!pem.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
                throw new InvalidOperationException("Let's Encrypt returned something that is not a certificate.");
            return pem;
        }
        finally
        {
            foreach (var t in tokens)
            {
                try { await removeChallenge(t); } catch { /* best effort */ }
            }
        }
    }

    // -- Protocol --------------------------------------------------------------------------

    private string Url(string name) =>
        _directory?[name]?.GetValue<string>() ?? throw new InvalidOperationException($"ACME directory has no {name}.");

    private async Task<JsonObject> PollAsync(string url, string what, CancellationToken ct)
    {
        for (var i = 0; i < 40; i++)
        {
            var body   = (await PostAsync(url, null, useJwk: false, ct)).Body;
            var status = body["status"]?.GetValue<string>();
            if (status == "valid") return body;
            if (status == "invalid")
            {
                var detail = body["challenges"]?.AsArray()
                    .Select(c => c?["error"]?["detail"]?.GetValue<string>())
                    .FirstOrDefault(d => d is not null)
                    ?? body["error"]?["detail"]?.GetValue<string>();
                throw new InvalidOperationException($"Let's Encrypt rejected the {what}: {detail ?? "no reason given"}");
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(2 + i, 6)), ct);
        }
        throw new TimeoutException($"Let's Encrypt did not finish the {what} in time.");
    }

    private async Task<(JsonObject Body, string? Location)> PostAsync(string url, JsonObject? payload, bool useJwk, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var resp = await SendAsync(url, payload, useJwk, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text)!.AsObject();
                return (body, resp.Headers.Location?.ToString());
            }

            var problem = TryParse(text);
            // A stale nonce is retried once with the fresh one from this response
            if (attempt == 0 && problem?["type"]?.GetValue<string>() == "urn:ietf:params:acme:error:badNonce") continue;
            throw new InvalidOperationException(
                $"Let's Encrypt: {problem?["detail"]?.GetValue<string>() ?? $"{(int)resp.StatusCode} {resp.ReasonPhrase}"}");
        }
    }

    private async Task<string> PostAsGetTextAsync(string url, CancellationToken ct)
    {
        using var resp = await SendAsync(url, null, useJwk: false, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private async Task<HttpResponseMessage> SendAsync(string url, JsonObject? payload, bool useJwk, CancellationToken ct)
    {
        _nonce ??= await NewNonceAsync(ct);

        var header = new JsonObject { ["alg"] = "ES256", ["nonce"] = _nonce, ["url"] = url };
        if (useJwk) header["jwk"] = Jwk();
        else        header["kid"] = _kid;

        var protectedB64 = B64(Encoding.UTF8.GetBytes(header.ToJsonString()));
        // POST-as-GET sends an empty payload ("")
        var payloadB64   = payload is null ? "" : B64(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        var signature    = _accountKey.SignData(Encoding.ASCII.GetBytes($"{protectedB64}.{payloadB64}"),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        var jws = new JsonObject { ["protected"] = protectedB64, ["payload"] = payloadB64, ["signature"] = B64(signature) };
        var content = new StringContent(jws.ToJsonString(), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/jose+json");

        var resp = await _http.PostAsync(url, content, ct);
        _nonce = resp.Headers.TryGetValues("Replay-Nonce", out var n) ? n.FirstOrDefault() : null;
        return resp;
    }

    private async Task<string> NewNonceAsync(CancellationToken ct)
    {
        using var req  = new HttpRequestMessage(HttpMethod.Head, Url("newNonce"));
        using var resp = await _http.SendAsync(req, ct);
        return resp.Headers.TryGetValues("Replay-Nonce", out var n) ? n.First()
            : throw new InvalidOperationException("Let's Encrypt did not return a nonce.");
    }

    private JsonObject Jwk()
    {
        var p = _accountKey.ExportParameters(false);
        // Members in lexicographic order: this exact form is also hashed for the thumbprint
        return new JsonObject { ["crv"] = "P-256", ["kty"] = "EC", ["x"] = B64(p.Q.X!), ["y"] = B64(p.Q.Y!) };
    }

    private string Thumbprint() => B64(SHA256.HashData(Encoding.UTF8.GetBytes(Jwk().ToJsonString())));

    private static JsonObject? TryParse(string text)
    {
        try { return JsonNode.Parse(text)?.AsObject(); } catch (JsonException) { return null; }
    }

    private static string B64(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _http.Dispose();
}
