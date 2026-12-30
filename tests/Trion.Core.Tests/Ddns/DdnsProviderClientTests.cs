using System.Net;
using System.Text;
using Trion.Core.Services.Ddns;
using Trion.Plugins.Sdk.Ddns;

namespace Trion.Core.Tests.Ddns;

public class DdnsProviderClientTests
{
    // Answers each request with the next queued reply and records what was asked
    private sealed class FakeHandler : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Uri, string? Auth, string? Body)> Requests = [];
        public readonly Queue<(HttpStatusCode Status, string Body)> Replies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                          request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var (status, body) = Replies.Count > 0 ? Replies.Dequeue() : (HttpStatusCode.OK, "");
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) };
        }
    }

    private static (DdnsProviderClient Client, FakeHandler Handler) Make(params (HttpStatusCode, string)[] replies)
    {
        var handler = new FakeHandler();
        foreach (var r in replies) handler.Replies.Enqueue(r);
        return (new DdnsProviderClient(new HttpClient(handler)), handler);
    }

    private static string Basic(string user, string pass) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));

    [Fact]
    public void Core_and_SDK_name_the_providers_alike()
    {
        // Stored settings carry the number: both enums must agree on every name and number
        Assert.Equal(Enum.GetNames<DdnsProviderKind>(), Enum.GetNames<DdnsProvider>());
        foreach (var name in Enum.GetNames<DdnsProvider>())
            Assert.Equal((int)Enum.Parse<DdnsProviderKind>(name), (int)Enum.Parse<DdnsProvider>(name));
    }

    [Fact]
    public void Every_provider_is_in_the_catalog_once()
    {
        var kinds = Enum.GetValues<DdnsProviderKind>().Where(k => k != DdnsProviderKind.None).ToList();
        Assert.Equal(kinds.Order(), DdnsProviders.All.Select(p => p.Kind).Order());
    }

    [Fact]
    public async Task Every_provider_has_an_update()
    {
        foreach (var kind in Enum.GetValues<DdnsProvider>().Where(k => k != DdnsProvider.None))
        {
            var (client, handler) = Make();
            await client.UpdateAsync(new DdnsOptions
            {
                Provider = kind, Hostname = "wow.example.com", ZoneId = kind == DdnsProvider.CustomDyndns2 ? "https://dyn.example.net/nic/update" : "example.com",
                Username = "u", Password = "p", Token = "t", ApiToken = "k",
            }, "203.0.113.7", CancellationToken.None);
            Assert.True(handler.Requests.Count > 0, $"{kind} sent nothing");
            Assert.All(handler.Requests, r => Assert.StartsWith("https://", r.Uri));
        }
    }

    [Theory]
    [InlineData("good 203.0.113.7", true)]
    [InlineData("nochg 203.0.113.7", true)]
    [InlineData("badauth", false)]
    [InlineData("nohost", false)]
    [InlineData("abuse", false)]
    [InlineData("911", false)]
    public void A_dyndns2_answer_is_read(string body, bool ok) =>
        Assert.Equal(ok, DdnsProviderClient.Dyndns2Answer("Test", body).Item1);

    [Fact]
    public async Task NoIp_gets_basic_auth_and_the_address()
    {
        var (client, handler) = Make((HttpStatusCode.OK, "good 203.0.113.7"));
        var (ok, _) = await client.UpdateAsync(new DdnsOptions
            { Provider = DdnsProvider.NoIp, Hostname = "realm.ddns.net", Username = "me", Password = "pw" }, "203.0.113.7", default);
        Assert.True(ok);
        var r = Assert.Single(handler.Requests);
        Assert.Equal("https://dynupdate.no-ip.com/nic/update?hostname=realm.ddns.net&myip=203.0.113.7", r.Uri);
        Assert.Equal(Basic("me", "pw"), r.Auth);
    }

    [Fact]
    public async Task Hurricane_Electric_signs_in_with_the_host_name_and_its_key()
    {
        var (client, handler) = Make((HttpStatusCode.OK, "nochg 203.0.113.7"));
        await client.UpdateAsync(new DdnsOptions
            { Provider = DdnsProvider.HurricaneElectric, Hostname = "wow.example.com", Password = "key" }, "203.0.113.7", default);
        Assert.Equal(Basic("wow.example.com", "key"), handler.Requests[0].Auth);
    }

    [Fact]
    public async Task Cloudflare_finds_the_record_by_name_when_no_id_is_given()
    {
        var (client, handler) = Make(
            (HttpStatusCode.OK, """{"success":true,"result":[{"id":"rec1"}]}"""),
            (HttpStatusCode.OK, """{"success":true}"""));
        var (ok, _) = await client.UpdateAsync(new DdnsOptions
            { Provider = DdnsProvider.Cloudflare, Hostname = "wow.example.com", ZoneId = "zone1", ApiToken = "tok" }, "203.0.113.7", default);
        Assert.True(ok);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Patch, handler.Requests[1].Method);
        Assert.EndsWith("/zones/zone1/dns_records/rec1", handler.Requests[1].Uri);
        Assert.Equal("Bearer tok", handler.Requests[1].Auth);
    }

    [Fact]
    public async Task Namecheap_sends_the_host_part_and_reads_its_errors()
    {
        var (client, handler) = Make((HttpStatusCode.OK, "<ErrCount>1</ErrCount><errors><Err1>Passwords do not match</Err1></errors>"));
        var (ok, error) = await client.UpdateAsync(new DdnsOptions
            { Provider = DdnsProvider.Namecheap, Hostname = "wow.example.com", ZoneId = "example.com", Password = "x" }, "203.0.113.7", default);
        Assert.False(ok);
        Assert.Contains("Passwords do not match", error);
        Assert.Contains("host=wow&domain=example.com", handler.Requests[0].Uri);
    }

    [Theory]
    [InlineData("wow.example.com", "example.com", "wow")]
    [InlineData("example.com", "example.com", "@")]
    [InlineData("a.b.example.com", "example.com", "a.b")]
    [InlineData("WOW.Example.com.", "example.com", "wow")]
    public void A_host_name_splits_into_domain_and_host(string hostname, string domain, string host) =>
        Assert.Equal((domain, host), DdnsProviderClient.Split(new DdnsOptions { Hostname = hostname, ZoneId = domain }));

    [Fact]
    public async Task A_custom_service_needs_an_https_address()
    {
        var (client, handler) = Make();
        var (ok, _) = await client.UpdateAsync(new DdnsOptions
            { Provider = DdnsProvider.CustomDyndns2, Hostname = "wow.example.com", ZoneId = "http://dyn.example.net/nic/update" }, "203.0.113.7", default);
        Assert.False(ok);
        Assert.Empty(handler.Requests);
    }
}
