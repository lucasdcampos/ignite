using System.Net.WebSockets;
using System.Text.Json;

namespace Ignite.Psn.RemotePlay;

/// <summary>A PSN push notification: its <c>dataType</c> and the whole JSON document.</summary>
public sealed record PsnNotification(string DataType, JsonElement Json)
{
    public const string SessionCreated = "psn:sessionManager:sys:remotePlaySession:created";
    public const string SessionDeleted = "psn:sessionManager:sys:remotePlaySession:deleted";
    public const string MemberCreated = "psn:sessionManager:sys:rps:members:created";
    public const string MemberDeleted = "psn:sessionManager:sys:rps:members:deleted";
    public const string CustomData1Updated = "psn:sessionManager:sys:rps:customData1:updated";
    public const string SessionMessageCreated = "psn:sessionManager:sys:rps:sessionMessage:created";

    /// <summary>Reads the string at a path such as <c>/body/data/customData1</c>.</summary>
    public string? StringAt(string path)
    {
        var element = Json;
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (element.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var index) && index < element.GetArrayLength())
                element = element[index];
            else if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
                return null;
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
    }

    public static PsnNotification? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement.Clone();
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("dataType", out var type) && type.GetString() is { } name
                ? new PsnNotification(name, root)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Source of PSN push notifications.</summary>
public interface IPsnPushChannel : IAsyncDisposable
{
    /// <summary>Returns the next notification; throws when the channel closes.</summary>
    Task<PsnNotification> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>The push notification WebSocket (docs/protocol/15-psn-session.md#2-push-notification-channel).</summary>
public sealed class PsnPushChannel : IPsnPushChannel
{
    private const int MaxMessageSize = 1024 * 1024;
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);

    private readonly ClientWebSocket _socket;

    private PsnPushChannel(ClientWebSocket socket) => _socket = socket;

    public static async Task<PsnPushChannel> ConnectAsync(string fqdn, string accessToken, CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.AddSubProtocol("np-pushpacket");
            socket.Options.SetRequestHeader("Authorization", $"Bearer {accessToken}");
            socket.Options.SetRequestHeader("User-Agent", "WebSocket++/0.8.2");
            socket.Options.SetRequestHeader("X-PSN-APP-TYPE", "REMOTE_PLAY");
            socket.Options.SetRequestHeader("X-PSN-APP-VER", "RemotePlay/1.0");
            socket.Options.SetRequestHeader("X-PSN-KEEP-ALIVE-STATUS-TYPE", "3");
            socket.Options.SetRequestHeader("X-PSN-OS-VER", "Windows/10.0");
            socket.Options.SetRequestHeader("X-PSN-PROTOCOL-VERSION", "2.1");
            socket.Options.SetRequestHeader("X-PSN-RECONNECTION", "false");

            // A keep-alive timeout makes the client send pings and expect pongs.
            socket.Options.KeepAliveInterval = PingInterval;
            socket.Options.KeepAliveTimeout = 3 * PingInterval;
            socket.Options.CollectHttpResponseDetails = true;
            await socket.ConnectAsync(new Uri($"wss://{fqdn}/np/pushNotification"), cancellationToken);
            return new PsnPushChannel(socket);
        }
        catch (Exception e) when (e is WebSocketException)
        {
            // A token from a sign-in without a client duid gets 403 (docs/protocol/15-psn-session.md).
            var forbidden = socket.HttpStatusCode == System.Net.HttpStatusCode.Forbidden;
            socket.Dispose();
            throw new PsnException("The PSN push notification channel could not be opened.", needsSignIn: forbidden, e);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<PsnNotification> ReceiveAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult result;
            do
            {
                result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                    throw new PsnException("PSN closed the push notification channel.");
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageSize)
                    throw new PsnException("A PSN push notification is too large.");
            }
            while (!result.EndOfMessage);

            if (PsnNotification.Parse(message.GetBuffer().AsSpan(0, (int)message.Length)) is { } notification)
                return notification;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException)
        {
        }

        _socket.Dispose();
    }
}
