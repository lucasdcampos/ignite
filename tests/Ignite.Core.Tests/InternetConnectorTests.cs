using System.Net;
using System.Text;
using System.Web;
using Ignite.Core.Account;
using Ignite.Core.Internet;
using Ignite.Core.Storage;
using Ignite.Protocol;
using Ignite.Protocol.Crypto;
using Ignite.Psn;
using Ignite.Psn.RemotePlay;

namespace Ignite.Core.Tests;

public sealed class InternetConnectorTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ignite-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void AccountStore_KeepsRefreshTokenProtected()
    {
        var paths = new AppPaths(_directory);
        new AccountStore(paths).Save(PsnAccountId.FromUserId(42), "player", "refresh-1");

        var store = new AccountStore(paths);
        Assert.Equal("refresh-1", store.RefreshToken);
        Assert.DoesNotContain("refresh-1", File.ReadAllText(paths.AccountFile), StringComparison.Ordinal);

        store.ReplaceRefreshToken("refresh-2");
        Assert.Equal("refresh-2", new AccountStore(paths).RefreshToken);
        Assert.Equal("player", new AccountStore(paths).OnlineName);
    }

    [Fact]
    public void Available_NeedsRefreshToken()
    {
        var account = new AccountStore(new AppPaths(_directory));
        account.Save(PsnAccountId.FromUserId(42));

        Assert.False(Connector(account, _ => new HttpResponseMessage(HttpStatusCode.OK)).Available);
    }

    [Fact]
    public async Task GetConsolesAsync_RefreshesTokenAndKeepsTheNewRefreshToken()
    {
        var account = new AccountStore(new AppPaths(_directory));
        account.Save(PsnAccountId.FromUserId(42), refreshToken: "old-refresh");
        var connector = Connector(account, request =>
        {
            if (request.RequestUri!.AbsoluteUri == PsnOAuthOptions.TokenEndpoint)
            {
                var form = HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync().Result);
                Assert.Equal("refresh_token", form["grant_type"]);
                Assert.Equal("old-refresh", form["refresh_token"]);
                return Json("""{"access_token":"fresh","refresh_token":"new-refresh","expires_in":3600}""");
            }

            Assert.Equal("fresh", request.Headers.Authorization?.Parameter);
            return Json("""{"clients":[{"duid":"aa","device":{"name":"PS5-838","enabledFeatures":["remotePlay"]}}]}""");
        });

        var consoles = await connector.GetConsolesAsync();

        Assert.Equal([new PsnConsole("aa", "PS5-838", true)], consoles);
        Assert.Equal("new-refresh", account.RefreshToken);
    }

    [Fact]
    public async Task GetConsolesAsync_ReusesTheAccessTokenUntilItIsAboutToExpire()
    {
        var account = new AccountStore(new AppPaths(_directory));
        account.Save(PsnAccountId.FromUserId(42), refreshToken: "refresh");
        var time = new ManualTime();
        var refreshes = 0;
        var connector = Connector(account, request =>
        {
            if (request.RequestUri!.AbsoluteUri == PsnOAuthOptions.TokenEndpoint)
                return Json($$"""{"access_token":"token-{{++refreshes}}","expires_in":3600}""");
            Assert.Equal($"token-{refreshes}", request.Headers.Authorization?.Parameter);
            return Json("""{"clients":[]}""");
        }, time);

        await connector.GetConsolesAsync();
        time.Advance(TimeSpan.FromMinutes(50));
        await connector.GetConsolesAsync();
        Assert.Equal(1, refreshes);

        time.Advance(TimeSpan.FromMinutes(6));
        await connector.GetConsolesAsync();
        Assert.Equal(2, refreshes);
    }

    [Fact]
    public async Task GetConsolesAsync_RefreshesAgainAfterAFailedRefresh()
    {
        var account = new AccountStore(new AppPaths(_directory));
        account.Save(PsnAccountId.FromUserId(42), refreshToken: "refresh");
        var attempts = 0;
        var connector = Connector(account, request => request.RequestUri!.AbsoluteUri == PsnOAuthOptions.TokenEndpoint
            ? ++attempts == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") }
                : Json("""{"access_token":"token","expires_in":3600}""")
            : Json("""{"clients":[]}"""));

        await Assert.ThrowsAsync<PsnException>(() => connector.GetConsolesAsync());
        await connector.GetConsolesAsync();
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task GetConsolesAsync_RefreshesForANewSignIn()
    {
        var account = new AccountStore(new AppPaths(_directory));
        account.Save(PsnAccountId.FromUserId(42), refreshToken: "first");
        var used = new List<string>();
        var connector = Connector(account, request =>
        {
            if (request.RequestUri!.AbsoluteUri != PsnOAuthOptions.TokenEndpoint)
                return Json("""{"clients":[]}""");
            used.Add(HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync().Result)["refresh_token"]!);
            return Json("""{"access_token":"token","expires_in":3600}""");
        });

        await connector.GetConsolesAsync();
        account.Save(PsnAccountId.FromUserId(43), refreshToken: "second");
        await connector.GetConsolesAsync();

        Assert.Equal(["first", "second"], used);
    }

    private static InternetConnector Connector(AccountStore account, Func<HttpRequestMessage, HttpResponseMessage> respond, TimeProvider? time = null)
    {
        var http = new HttpClient(new FakeHandler(respond));
        return new InternetConnector(http, new PsnOAuthOptions("id", "secret"), account, RpCryptTables.Default, time: time);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
