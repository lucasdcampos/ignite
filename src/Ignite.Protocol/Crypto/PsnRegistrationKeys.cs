namespace Ignite.Protocol.Crypto;

/// <summary>
/// Keys that replace the PIN when registering over PSN: data1 and data2 are chosen by the
/// client when it starts the session, customData1 is published by the console
/// (docs/protocol/15-psn-session.md).
/// </summary>
public sealed record PsnRegistrationKeys(byte[] Data1, byte[] Data2, byte[] CustomData1);
