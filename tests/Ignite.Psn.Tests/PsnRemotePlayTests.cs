using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Web;
using Ignite.Psn.RemotePlay;

namespace Ignite.Psn.Tests;

public class PsnRemotePlayTests
{
    private const string Token = "access-token";
    private const string ConsoleDuid = "aabbccdd00112233445566778899aabbccddeeff00112233445566778899aabb";
    private const string SessionId = "0f1e2d3c-4b5a-4968-8776-a5b4c3d2e1f0";

    [Fact]
    public void LoginUri_CarriesClientDeviceId()
    {
        var client = new PsnAuthClient(new HttpClient(), new PsnOAuthOptions("id", "secret"));

        var duid = HttpUtility.ParseQueryString(client.LoginUri.Query)["duid"];

        Assert.Equal(client.ClientDeviceId, duid);
        Assert.Matches("^0000000700410080[0-9a-f]{32}$", duid);
    }

    [Fact]
    public async Task GetConsolesAsync_ReadsDuidNameAndRemotePlay()
    {
        var api = Api(request =>
        {
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Token, request.Headers.Authorization?.Parameter);
            Assert.Contains("platform=PS5", request.RequestUri!.Query, StringComparison.Ordinal);
            return Json("""{"clients":[{"duid":"AABB","device":{"name":"PS5-838","enabledFeatures":["remotePlay"]}},{"duid":"ccdd","device":{"name":"Other","enabledFeatures":[]}}]}""");
        });

        var consoles = await api.GetConsolesAsync(Token);

        Assert.Equal([new PsnConsole("aabb", "PS5-838", true), new PsnConsole("ccdd", "Other", false)], consoles);
    }

    [Fact]
    public async Task CreateSessionAsync_SendsPushContextAndReadsIds()
    {
        string? body = null;
        var api = Api(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return Json($$"""{"remotePlaySessions":[{"sessionId":"{{SessionId}}","members":[{"accountId":"1234567890123"}]}]}""");
        });

        var (sessionId, accountId) = await api.CreateSessionAsync(Token, "push-context");

        Assert.Equal(SessionId, sessionId);
        Assert.Equal(1234567890123, accountId);
        Assert.Equal("""{"remotePlaySessions":[{"members":[{"accountId":"me","deviceUniqueId":"me","platform":"me","pushContexts":[{"pushContextId":"push-context"}]}]}]}""", body);
    }

    [Fact]
    public async Task StartRemotePlayAsync_EmbedsInitialParamsAsString()
    {
        string? body = null;
        var api = Api(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            Assert.Equal("RpNetHttpUtilImpl", request.Headers.UserAgent.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await api.StartRemotePlayAsync(Token, ConsoleDuid, 42, SessionId, Enumerable.Repeat((byte)0xFB, 16).ToArray(), new byte[16]);

        Assert.Equal(
            "{\"commandDetail\":{\"commandType\":\"remotePlay\",\"duid\":\"" + ConsoleDuid + "\",\"messageDestination\":\"SQS\",\"parameters\":{\"initialParams\":"
            + "\"{\\\"accountId\\\":42,\\\"roomId\\\":0,\\\"sessionId\\\":\\\"" + SessionId + "\\\",\\\"clientType\\\":\\\"Windows\\\",\\\"data1\\\":\\\"+/v7+/v7+/v7+/v7+/v7+w==\\\",\\\"data2\\\":\\\"AAAAAAAAAAAAAAAAAAAAAA==\\\"}\"},"
            + "\"platform\":\"PS5\"}}",
            body);
    }

    [Fact]
    public async Task SendSessionMessageAsync_WrapsBodyInPayload()
    {
        string? body = null;
        Uri? uri = null;
        var api = Api(request =>
        {
            uri = request.RequestUri;
            body = request.Content!.ReadAsStringAsync().Result;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await api.SendSessionMessageAsync(Token, SessionId, 42, ConsoleDuid, "{\"action\":\"RESULT\"}");

        Assert.EndsWith($"/remotePlaySessions/{SessionId}/sessionMessage", uri!.AbsolutePath, StringComparison.Ordinal);
        Assert.Equal(
            "{\"channel\":\"remote_play:1\",\"payload\":\"ver=1.0, type=text, body={\\\"action\\\":\\\"RESULT\\\"}\",\"to\":[{\"accountId\":\"42\",\"deviceUniqueId\":\"" + ConsoleDuid + "\",\"platform\":\"PS5\"}]}",
            body);
    }

    [Fact]
    public void DecodeCustomData1_DecodesTwiceAndKeepsSixteenBytes()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i * 3)).ToArray();
        var twice = Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToBase64String(key)));

        Assert.Equal(32, twice.Length);
        Assert.Equal(key, PsnRemotePlaySession.DecodeCustomData1(twice));
        Assert.Null(PsnRemotePlaySession.DecodeCustomData1("not base64!"));
    }

    [Fact]
    public async Task Session_OpensStartsExchangesMessagesAndLeaves()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var push = new FakePush();
        var requests = new List<string>();
        var customData1 = Enumerable.Range(0, 16).Select(i => (byte)(0x30 + i)).ToArray();
        var api = Api(request =>
        {
            lock (requests)
                requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/remotePlaySessions", StringComparison.Ordinal))
            {
                push.Send(PsnNotification.SessionCreated, "{}");
                push.Send(PsnNotification.MemberCreated, "{\"members\":[{\"deviceUniqueId\":\"client\"}]}");
                return Json($$"""{"remotePlaySessions":[{"sessionId":"{{SessionId}}","members":[{"accountId":42}]}]}""");
            }

            if (request.RequestUri!.AbsolutePath.EndsWith("/commands", StringComparison.Ordinal))
            {
                push.Send(PsnNotification.CustomData1Updated, $"{{\"customData1\":\"{Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToBase64String(customData1)))}\"}}");
                push.Send(PsnNotification.MemberCreated, $"{{\"members\":[{{\"deviceUniqueId\":\"{ConsoleDuid.ToUpperInvariant()}\"}}]}}");
            }

            if (request.Method == HttpMethod.Delete)
                push.Send(PsnNotification.MemberDeleted, "{}");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var session = await PsnRemotePlaySession.OpenAsync(api, push, _ => Task.FromResult(Token), cancellationToken: timeout.Token);
        Assert.Equal((SessionId, 42L), (session.SessionId, session.AccountId));

        var keys = await session.StartAsync(ConsoleDuid, timeout.Token);
        Assert.Equal(customData1, keys.CustomData1);
        Assert.Equal(16, keys.Data1.Length);

        push.Send(PsnNotification.SessionMessageCreated, "{\"sessionMessage\":{\"payload\":\"ver=1.0, type=text, body={\\\"action\\\":\\\"OFFER\\\"}\"}}");
        Assert.Equal("{\"action\":\"OFFER\"}", await session.ReceiveMessageAsync(timeout.Token));

        await session.SendMessageAsync("hello", timeout.Token);
        await session.DisposeAsync();

        Assert.Equal(
            [
                "POST /api/sessionManager/v1/remotePlaySessions",
                "POST /api/cloudAssistedNavigation/v2/users/me/commands",
                $"POST /api/sessionManager/v1/remotePlaySessions/{SessionId}/sessionMessage",
                $"DELETE /api/sessionManager/v1/remotePlaySessions/{SessionId}/members/me",
            ],
            requests);
        Assert.True(push.Disposed);
    }

    [Fact]
    public async Task Session_StartTimesOutWhenConsoleDoesNotJoin()
    {
        var push = new FakePush();
        var api = Api(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/remotePlaySessions", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                push.Send(PsnNotification.SessionCreated, "{}");
                push.Send(PsnNotification.MemberCreated, "{}");
                return Json($$"""{"remotePlaySessions":[{"sessionId":"{{SessionId}}","members":[{"accountId":42}]}]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        await using var session = await PsnRemotePlaySession.OpenAsync(api, push, _ => Task.FromResult(Token));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.StartAsync(ConsoleDuid, cancel.Token));
    }

    private static PsnRemotePlayApi Api(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new HttpClient(new FakeHandler(respond)));

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakePush : IPsnPushChannel
    {
        private readonly Channel<PsnNotification> _notifications = Channel.CreateUnbounded<PsnNotification>();

        public bool Disposed { get; private set; }

        public void Send(string dataType, string data)
        {
            var json = $"{{\"dataType\":\"{dataType}\",\"body\":{{\"data\":{data}}}}}";
            _notifications.Writer.TryWrite(PsnNotification.Parse(Encoding.UTF8.GetBytes(json))!);
        }

        public async Task<PsnNotification> ReceiveAsync(CancellationToken cancellationToken) =>
            await _notifications.Reader.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
