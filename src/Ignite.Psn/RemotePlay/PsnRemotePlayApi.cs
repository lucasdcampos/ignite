using System.Buffers;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Ignite.Psn.RemotePlay;

/// <summary>A console the PSN account can reach over the internet.</summary>
public sealed record PsnConsole(string Duid, string Name, bool RemotePlayEnabled);

/// <summary>The PSN HTTP endpoints of an internet connection (docs/protocol/15-psn-session.md).</summary>
public sealed class PsnRemotePlayApi(HttpClient http)
{
    private const string ClientsUrl = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients?platform=PS5&includeFields=device&limit=10&offset=0";
    private const string PushServerUrl = "https://mobile-pushcl.np.communication.playstation.net/np/serveraddr?version=2.1&fields=keepAliveStatus&keepAliveStatusType=3";
    private const string SessionsUrl = "https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions";
    private const string CommandsUrl = "https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/commands";
    private const string Platform = "PS5";

    // The relaxed encoder keeps '+' and '/' of base64 values unescaped, like the official app.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<IReadOnlyList<PsnConsole>> GetConsolesAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, ClientsUrl, accessToken);
        request.Headers.AcceptLanguage.ParseAdd("jp");
        using var json = await SendForJsonAsync(request, cancellationToken);

        var consoles = new List<PsnConsole>();
        foreach (var client in json.RootElement.GetProperty("clients").EnumerateArray())
        {
            var device = client.GetProperty("device");
            var remotePlay = device.TryGetProperty("enabledFeatures", out var features)
                && features.EnumerateArray().Any(f => f.GetString() == "remotePlay");
            consoles.Add(new PsnConsole(
                client.GetProperty("duid").GetString()!.ToLowerInvariant(),
                device.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                remotePlay));
        }

        return consoles;
    }

    public async Task<string> GetPushServerAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, PushServerUrl, accessToken);
        using var json = await SendForJsonAsync(request, cancellationToken);
        return json.RootElement.GetProperty("fqdn").GetString() ?? throw new PsnException("The push server lookup has no fqdn.");
    }

    /// <summary>Creates the Remote Play session bound to the push channel; returns its id and the account id.</summary>
    public async Task<(string SessionId, long AccountId)> CreateSessionAsync(string accessToken, string pushContextId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, SessionsUrl, accessToken);
        request.Content = JsonContent(json =>
        {
            json.WriteStartObject();
            json.WriteStartArray("remotePlaySessions");
            json.WriteStartObject();
            json.WriteStartArray("members");
            json.WriteStartObject();
            json.WriteString("accountId", "me");
            json.WriteString("deviceUniqueId", "me");
            json.WriteString("platform", "me");
            json.WriteStartArray("pushContexts");
            json.WriteStartObject();
            json.WriteString("pushContextId", pushContextId);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        });
        using var response = await SendForJsonAsync(request, cancellationToken);

        var session = response.RootElement.GetProperty("remotePlaySessions")[0];
        var sessionId = session.GetProperty("sessionId").GetString() ?? throw new PsnException("The session has no id.");
        var accountId = session.GetProperty("members")[0].GetProperty("accountId");
        return (sessionId, accountId.ValueKind == JsonValueKind.Number
            ? accountId.GetInt64()
            : long.Parse(accountId.GetString()!, NumberStyles.Integer, CultureInfo.InvariantCulture));
    }

    /// <summary>Asks the console to join the session; this wakes it from rest mode.</summary>
    public async Task StartRemotePlayAsync(string accessToken, string consoleDuid, long accountId, string sessionId, byte[] data1, byte[] data2, CancellationToken cancellationToken = default)
    {
        var initialParams = Json(json =>
        {
            json.WriteStartObject();
            json.WriteNumber("accountId", accountId);
            json.WriteNumber("roomId", 0);
            json.WriteString("sessionId", sessionId);
            json.WriteString("clientType", "Windows");
            json.WriteString("data1", Convert.ToBase64String(data1));
            json.WriteString("data2", Convert.ToBase64String(data2));
            json.WriteEndObject();
        });

        using var request = Request(HttpMethod.Post, CommandsUrl, accessToken);
        request.Headers.UserAgent.ParseAdd("RpNetHttpUtilImpl");
        request.Content = JsonContent(json =>
        {
            json.WriteStartObject();
            json.WriteStartObject("commandDetail");
            json.WriteString("commandType", "remotePlay");
            json.WriteString("duid", consoleDuid);
            json.WriteString("messageDestination", "SQS");
            json.WriteStartObject("parameters");
            json.WriteString("initialParams", initialParams);
            json.WriteEndObject();
            json.WriteString("platform", Platform);
            json.WriteEndObject();
            json.WriteEndObject();
        });
        using var response = await http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task SendSessionMessageAsync(string accessToken, string sessionId, long accountId, string consoleDuid, string body, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, $"{SessionsUrl}/{sessionId}/sessionMessage", accessToken);
        request.Content = JsonContent(json =>
        {
            json.WriteStartObject();
            json.WriteString("channel", "remote_play:1");
            json.WriteString("payload", $"ver=1.0, type=text, body={body}");
            json.WriteStartArray("to");
            json.WriteStartObject();
            json.WriteString("accountId", accountId.ToString(CultureInfo.InvariantCulture));
            json.WriteString("deviceUniqueId", consoleDuid);
            json.WriteString("platform", Platform);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        });
        using var response = await http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task LeaveSessionAsync(string accessToken, string sessionId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Delete, $"{SessionsUrl}/{sessionId}/members/me", accessToken);
        using var response = await http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static string Json(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, WriterOptions))
            write(json);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static StringContent JsonContent(Action<Utf8JsonWriter> write) =>
        new(Json(write), Encoding.UTF8, "application/json");

    private async Task<JsonDocument> SendForJsonAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await http.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new PsnException($"PSN request to {response.RequestMessage?.RequestUri?.AbsolutePath} failed with {(int)response.StatusCode}: {body}");
    }
}
