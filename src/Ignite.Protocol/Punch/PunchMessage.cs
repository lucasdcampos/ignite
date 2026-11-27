using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Ignite.Protocol.Punch;

public enum PunchAction
{
    Unknown,
    Offer,
    Result,
    Accept,
    Terminate,
}

public enum CandidateType
{
    Static,
    Local,
    Stun,
    Derived,
}

/// <summary>An address where one side may be reachable (docs/protocol/16-hole-punching.md#client-candidates).</summary>
public sealed record PunchCandidate(CandidateType Type, IPAddress Address, int Port, IPAddress MappedAddress, int MappedPort)
{
    public PunchCandidate(CandidateType type, IPEndPoint endPoint)
        : this(type, endPoint.Address, endPoint.Port, IPAddress.Any, 0)
    {
    }

    public IPEndPoint EndPoint => new(Address, Port);
}

/// <summary>The <c>connRequest</c> of an OFFER or ACCEPT.</summary>
public sealed record ConnectionRequest(
    int Sid,
    int PeerSid,
    int NatType,
    IReadOnlyList<PunchCandidate> Candidates,
    byte[] LocalHashedId);

/// <summary>
/// Body of a PSN session message between the client and the console
/// (docs/protocol/16-hole-punching.md#session-message-body).
/// </summary>
public sealed record PunchMessage(PunchAction Action, int RequestId, int Error = 0, ConnectionRequest? Request = null)
{
    private const string EmptyPeerAddress = "\"localPeerAddr\":";
    private static readonly string ZeroSessionKey = Convert.ToBase64String(new byte[16]);

    public static PunchMessage Acknowledge(int requestId) => new(PunchAction.Result, requestId);

    /// <summary>Serializes a client message; <paramref name="accountId"/> goes into <c>localPeerAddr</c>.</summary>
    public string Serialize(long accountId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        // The relaxed encoder keeps '+' and '/' of base64 values unescaped, as the console sends them.
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            json.WriteString("action", ActionName(Action));
            json.WriteNumber("reqId", RequestId);
            json.WriteNumber("error", Error);
            json.WritePropertyName("connRequest");
            json.WriteStartObject();
            if (Request is { } request)
                WriteRequest(json, request, accountId);
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Parses a console message. Returns null when the body is not a punch message.</summary>
    public static PunchMessage? Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(RepairPeerAddress(body));
            var root = document.RootElement;
            var action = ParseAction(root.GetProperty("action").GetString());
            var requestId = root.TryGetProperty("reqId", out var id) ? id.GetInt32() : 0;
            var error = root.TryGetProperty("error", out var e) ? e.GetInt32() : 0;
            ConnectionRequest? request = null;
            if (root.TryGetProperty("connRequest", out var conn) && conn.ValueKind == JsonValueKind.Object && conn.EnumerateObject().Any())
                request = ParseRequest(conn);
            return new PunchMessage(action, requestId, error, request);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    // The console may send "localPeerAddr" without a value, which is not valid JSON.
    private static string RepairPeerAddress(string body)
    {
        var start = body.IndexOf(EmptyPeerAddress, StringComparison.Ordinal);
        if (start < 0)
            return body;
        var valueStart = start + EmptyPeerAddress.Length;
        var rest = body.AsSpan(valueStart).TrimStart();
        return rest.Length > 0 && rest[0] is ',' or '}'
            ? string.Concat(body.AsSpan(0, valueStart), "{}", body.AsSpan(valueStart))
            : body;
    }

    private static void WriteRequest(Utf8JsonWriter json, ConnectionRequest request, long accountId)
    {
        json.WriteNumber("sid", request.Sid);
        json.WriteNumber("peerSid", request.PeerSid);
        json.WriteString("skey", ZeroSessionKey);
        json.WriteNumber("natType", request.NatType);
        json.WritePropertyName("candidate");
        json.WriteStartArray();
        foreach (var candidate in request.Candidates)
        {
            json.WriteStartObject();
            json.WriteString("type", candidate.Type.ToString().ToUpperInvariant());
            json.WriteString("addr", candidate.Address.ToString());
            json.WriteString("mappedAddr", candidate.MappedAddress.ToString());
            json.WriteNumber("port", candidate.Port);
            json.WriteNumber("mappedPort", candidate.MappedPort);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteString("defaultRouteMacAddr", "");
        json.WritePropertyName("localPeerAddr");
        json.WriteStartObject();
        json.WriteString("accountId", accountId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        json.WriteString("platform", "REMOTE_PLAY");
        json.WriteEndObject();
        json.WriteString("localHashedId", request.LocalHashedId.Length == 0 ? "" : Convert.ToBase64String(request.LocalHashedId));
    }

    private static ConnectionRequest ParseRequest(JsonElement conn)
    {
        var candidates = new List<PunchCandidate>();
        if (conn.TryGetProperty("candidate", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (!IPAddress.TryParse(item.GetProperty("addr").GetString(), out var address))
                    continue;
                _ = IPAddress.TryParse(item.TryGetProperty("mappedAddr", out var m) ? m.GetString() : null, out var mapped);
                candidates.Add(new PunchCandidate(
                    ParseCandidateType(item.GetProperty("type").GetString()),
                    address,
                    item.GetProperty("port").GetInt32(),
                    mapped ?? IPAddress.Any,
                    item.TryGetProperty("mappedPort", out var mp) ? mp.GetInt32() : 0));
            }
        }

        var hashedId = conn.TryGetProperty("localHashedId", out var h) && h.GetString() is { Length: > 0 } text
            ? Convert.FromBase64String(text)
            : [];
        return new ConnectionRequest(
            conn.GetProperty("sid").GetInt32(),
            conn.TryGetProperty("peerSid", out var peer) ? peer.GetInt32() : 0,
            conn.TryGetProperty("natType", out var nat) ? nat.GetInt32() : 0,
            candidates,
            hashedId);
    }

    private static string ActionName(PunchAction action) => action switch
    {
        PunchAction.Offer => "OFFER",
        PunchAction.Result => "RESULT",
        PunchAction.Accept => "ACCEPT",
        PunchAction.Terminate => "TERMINATE",
        _ => "UNKNOWN",
    };

    private static PunchAction ParseAction(string? name) => name switch
    {
        "OFFER" => PunchAction.Offer,
        "RESULT" => PunchAction.Result,
        "ACCEPT" => PunchAction.Accept,
        "TERMINATE" => PunchAction.Terminate,
        _ => PunchAction.Unknown,
    };

    private static CandidateType ParseCandidateType(string? name) => name switch
    {
        "LOCAL" => CandidateType.Local,
        "STUN" => CandidateType.Stun,
        "DERIVED" => CandidateType.Derived,
        _ => CandidateType.Static,
    };
}
