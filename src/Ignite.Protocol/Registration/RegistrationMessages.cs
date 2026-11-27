using System.Globalization;
using System.Text;
using Ignite.Protocol.Crypto;
using Ignite.Protocol.Http;

namespace Ignite.Protocol.Registration;

public static class RegistrationMessages
{
    public const string ClientType = "dabfa2ec873de5839bee8d3f4c0239c4282c07c25c6077a2931afcf0adc0d34f";

    private const int InnerHeaderOffset = 0x1E0;
    private const byte Filler = (byte)'A';
    private const int Key0OffsetPosition = 0x18D;
    private const int AeropauseHighPosition = 0xC7;
    private const int AeropauseLowPosition = 0x191;
    private const string DefaultHost = "10.0.2.15";

    /// <summary>Builds the binary registration payload and the cipher that protects the exchange.</summary>
    public static (byte[] Payload, RpCipher Cipher) BuildPayload(
        RpCryptTables tables,
        byte[] ambassador,
        PsnAccountId accountId,
        uint pin) =>
        BuildPayload(
            accountId,
            key0Offset => RpCipher.ForRegistration(tables, ambassador, key0Offset, pin),
            key1Offset => RpCipher.Aeropause(tables, ambassador, key1Offset));

    /// <summary>Registration payload of an internet connection (docs/protocol/04-registration.md#registration-over-psn).</summary>
    public static (byte[] Payload, RpCipher Cipher) BuildPsnPayload(
        RpCryptTables tables,
        byte[] ambassador,
        PsnAccountId accountId,
        PsnRegistrationKeys keys) =>
        BuildPayload(
            accountId,
            key0Offset => RpCipher.ForPsnRegistration(tables, ambassador, key0Offset, keys),
            key1Offset => RpCipher.PsnAeropause(tables, ambassador, key1Offset));

    /// <param name="host">The <c>HOST</c> value: any address on a LAN, the client's LAN address over PSN.</param>
    public static string RequestHead(int payloadLength, string host = DefaultHost) =>
        "POST /sie/ps5/rp/sess/rgst HTTP/1.1\r\n HTTP/1.1\r\n"
        + $"HOST: {host}\r\n"
        + "User-Agent: remoteplay Windows\r\n"
        + "Connection: close\r\n"
        + $"Content-Length: {payloadLength.ToString(CultureInfo.InvariantCulture)}\r\n"
        + "RP-Version: 1.0\r\n"
        + "\r\n";

    private static (byte[] Payload, RpCipher Cipher) BuildPayload(
        PsnAccountId accountId,
        Func<int, RpCipher> createCipher,
        Func<int, byte[]> createAeropause)
    {
        var inner = Encoding.ASCII.GetBytes(
            $"Client-Type: {ClientType}\r\nNp-AccountId: {accountId.ToBase64()}\r\n");

        var payload = new byte[InnerHeaderOffset + inner.Length];
        payload.AsSpan(0, InnerHeaderOffset).Fill(Filler);

        var key0Offset = payload[Key0OffsetPosition] & 0x1F;
        var key1Offset = payload[0] >> 3;

        var cipher = createCipher(key0Offset);
        var aeropause = createAeropause(key1Offset);
        aeropause.AsSpan(8, 8).CopyTo(payload.AsSpan(AeropauseHighPosition));
        aeropause.AsSpan(0, 8).CopyTo(payload.AsSpan(AeropauseLowPosition));

        cipher.Encrypt(0, inner).CopyTo(payload.AsSpan(InnerHeaderOffset));
        return (payload, cipher);
    }

    public static RegisteredConsole ParseResponseBody(ReadOnlySpan<byte> decryptedBody)
    {
        var fields = RpHttpResponse.ParseHeaderLines(Encoding.ASCII.GetString(decryptedBody));

        var registKeyText = ParseHex(fields, "PS5-RegistKey");
        var rpKey = ParseHex(fields, "RP-Key");
        var mac = ParseHex(fields, "PS5-Mac");
        if (registKeyText is null || registKeyText.Length > RegisteredConsole.RegistKeySize
            || rpKey?.Length != RegisteredConsole.RpKeySize
            || mac?.Length != RegisteredConsole.MacAddressSize)
        {
            throw new RemotePlayException(RemotePlayError.InvalidResponse, "Registration response is missing required keys.");
        }

        var registKey = new byte[RegisteredConsole.RegistKeySize];
        registKeyText.CopyTo(registKey, 0);

        _ = int.TryParse(fields.GetValueOrDefault("RP-KeyType"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var keyType);
        return new RegisteredConsole(registKey, rpKey, keyType, mac, fields.GetValueOrDefault("PS5-Nickname"));
    }

    private static byte[]? ParseHex(Dictionary<string, string> fields, string name)
    {
        if (!fields.TryGetValue(name, out var value))
            return null;
        try
        {
            return Convert.FromHexString(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
