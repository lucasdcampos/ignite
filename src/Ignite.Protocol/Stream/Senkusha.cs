using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Google.Protobuf;
using Ignite.Protocol.Stream.Messages;
using Ignite.Protocol.Takion;
using static Ignite.Protocol.Stream.Messages.TakionMessage.Types;

namespace Ignite.Protocol.Stream;

/// <summary>
/// Network probe run before streaming (docs/protocol/10-senkusha.md): measures the RTT and
/// the largest packets the path carries in each direction.
/// </summary>
public sealed class Senkusha : ITakionHandler
{
    public const int DefaultPort = 9297;
    public const uint ProbeTakionVersion = 9;

    private const int PingCount = 10;
    private const int PingDatagramSize = 0x224;
    private const int V7HeaderSize = 0x12;
    private const int FrameIndexOffset = 3;
    private const ushort PingUnitsTotal = 0x800;
    private const byte PingCodec = 0xFF;
    private static readonly TimeSpan ExpectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PongTimeout = TimeSpan.FromSeconds(1);

    private const int MinMtu = 576;
    private const int MaxMtu = 1454;
    private const int MtuAttempts = 3;
    private const int IpUdpHeaderSize = 28;
    private const uint StartClientMtuId = 1;
    private const uint EndClientMtuId = 2;
    private static readonly TimeSpan MinMtuTimeout = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan MaxMtuTimeout = TimeSpan.FromMilliseconds(500);

    private readonly TaskCompletionSource _protocolAck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _bang = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _clientMtuStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<long>? _pong;
    private uint _pingTag;
    private TaskCompletionSource? _mtuProbe;
    private uint _mtuRequestId;

    private Senkusha()
    {
    }

    public static Task<NetworkProbe> RunAsync(IPEndPoint console, CancellationToken cancellationToken = default) =>
        RunAsync(probe => TakionConnection.ConnectAsync(console, probe, dontFragment: true, encrypted: false, cancellationToken), cancellationToken);

    /// <summary>Probes over the punched data path of an internet connection, leaving the socket open for the stream.</summary>
    public static Task<NetworkProbe> RunAsync(Socket dataPath, CancellationToken cancellationToken = default) =>
        RunAsync(probe => TakionConnection.ConnectAsync(dataPath, ownsSocket: false, probe, dontFragment: true, encrypted: false, cancellationToken), cancellationToken);

    private static async Task<NetworkProbe> RunAsync(Func<Senkusha, Task<TakionConnection>> connect, CancellationToken cancellationToken)
    {
        var probe = new Senkusha();
        await using var takion = await connect(probe);

        await takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Takionprotocolrequest,
            TakionProtocolRequest = new TakionProtocolRequestPayload { SupportedTakionVersions = { ProbeTakionVersion } },
        }.ToByteArray(), cancellationToken: cancellationToken);
        await WaitAsync(probe._protocolAck.Task, cancellationToken);

        await takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Big,
            BigPayload = new BigPayload { ClientVersion = ProbeTakionVersion, SessionKey = "", LaunchSpec = "", EncryptedKey = ByteString.Empty },
        }.ToByteArray(), cancellationToken: cancellationToken);
        await WaitAsync(probe._bang.Task, cancellationToken);

        var rtt = await probe.MeasureRttAsync(takion, cancellationToken);
        var mtu = await probe.MeasureMtuAsync(takion, rtt, cancellationToken);

        await takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Disconnect,
            DisconnectPayload = new DisconnectPayload { Reason = "Client Disconnecting" },
        }.ToByteArray(), cancellationToken: cancellationToken);

        var rttMilliseconds = Math.Max(1, (int)Math.Round(rtt.TotalMilliseconds));
        return new NetworkProbe(mtu.In, mtu.Out, rttMilliseconds);
    }

    void ITakionHandler.OnData(TakionDataType type, ReadOnlySpan<byte> data)
    {
        if (type != TakionDataType.Protobuf)
            return;
        TakionMessage message;
        try
        {
            message = TakionMessage.Parser.ParseFrom(data);
        }
        catch (InvalidProtocolBufferException)
        {
            return;
        }

        if (message.Type == PayloadType.Takionprotocolrequestack)
            _protocolAck.TrySetResult();
        else if (message.Type == PayloadType.Bang)
            _bang.TrySetResult();
        else if (message.SenkushaPayload is { Command: SenkushaPayload.Types.Command.ClientMtuCommand, ClientMtuCommand.Id: StartClientMtuId })
            _clientMtuStarted.TrySetResult();
    }

    void ITakionHandler.OnAvPacket(ReadOnlySpan<byte> datagram, ulong keyPos)
    {
        if (datagram.Length < V7HeaderSize)
            return;
        var type = TakionPackets.TypeOf(datagram);
        if (type == TakionPacketType.Audio
            && datagram.Length >= V7HeaderSize + 8
            && BinaryPrimitives.ReadUInt32BigEndian(datagram[(V7HeaderSize + 4)..]) == _pingTag)
        {
            _pong?.TrySetResult(Stopwatch.GetTimestamp());
        }
        else if (type == TakionPacketType.Video && BinaryPrimitives.ReadUInt16BigEndian(datagram[FrameIndexOffset..]) == (ushort)_mtuRequestId)
        {
            _mtuProbe?.TrySetResult();
        }
    }

    void ITakionHandler.OnClosed(Exception? exception)
    {
    }

    /// <param name="size">Datagram size; MTU probes pad the ping to the size being tested.</param>
    internal static byte[] BuildPing(ushort testIndex, ushort pingIndex, uint tag, int size = PingDatagramSize)
    {
        var datagram = new byte[size];
        datagram[0] = (byte)TakionPacketType.Audio;
        BinaryPrimitives.WriteUInt16BigEndian(datagram.AsSpan(3), testIndex);
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(5), (uint)(((PingUnitsTotal - 1) & 0x7FF) << 10) | ((uint)pingIndex << 21));
        datagram[9] = PingCodec;
        BinaryPrimitives.WriteUInt32BigEndian(datagram.AsSpan(V7HeaderSize + 4), tag);
        return datagram;
    }

    private async Task<TimeSpan> MeasureRttAsync(TakionConnection takion, CancellationToken cancellationToken)
    {
        await SendEchoAsync(takion, true, cancellationToken);

        var total = TimeSpan.Zero;
        var successful = 0;
        for (ushort ping = 0; ping < PingCount; ping++)
        {
            _pingTag = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
            _pong = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = Stopwatch.GetTimestamp();
            await takion.SendRawAsync(BuildPing(0, ping, _pingTag), cancellationToken);

            var completed = await Task.WhenAny(_pong.Task, Task.Delay(PongTimeout, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (completed != _pong.Task)
                continue;
            total += Stopwatch.GetElapsedTime(sent, await _pong.Task);
            successful++;
        }

        await SendEchoAsync(takion, false, cancellationToken);

        if (successful == 0)
            throw new RemotePlayException(RemotePlayError.InvalidResponse, "The console answered no senkusha ping.");
        return total / successful;
    }

    /// <summary>
    /// The MTU-in and MTU-out tests. A console that answers no MTU probe at all keeps the
    /// defaults, so it streams as it did without the tests.
    /// </summary>
    private async Task<(int In, int Out)> MeasureMtuAsync(TakionConnection takion, TimeSpan rtt, CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromTicks(Math.Clamp(rtt.Ticks * 5, MinMtuTimeout.Ticks, MaxMtuTimeout.Ticks));
        var mtuIn = await SearchMtuAsync(MaxMtu, size => ProbeMtuInAsync(takion, size, timeout, cancellationToken));
        if (!mtuIn.Answered)
            return (NetworkProbe.LanDefault.MtuIn, NetworkProbe.LanDefault.MtuOut);

        await SendClientMtuAsync(takion, StartClientMtuId, state: true, mtuIn.Mtu, mtuIn.Mtu, cancellationToken);
        var started = await Task.WhenAny(_clientMtuStarted.Task, Task.Delay(ExpectTimeout, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (started != _clientMtuStarted.Task)
            return (mtuIn.Mtu, mtuIn.Mtu);

        var attempt = 0;
        var mtuOut = await SearchMtuAsync(mtuIn.Mtu, size => ProbeMtuOutAsync(takion, size, (ushort)attempt++, timeout, cancellationToken));
        await SendClientMtuAsync(takion, EndClientMtuId, state: false, mtuOut.Max, mtuIn.Mtu, cancellationToken);
        return (mtuIn.Mtu, mtuOut.Mtu);
    }

    /// <summary>Binary search of the largest working size (docs/protocol/10-senkusha.md#mtu-tests).</summary>
    internal static async Task<(int Mtu, int Max, bool Answered)> SearchMtuAsync(int start, Func<int, Task<bool>> probe)
    {
        var min = MinMtu;
        var max = MaxMtu;
        var current = start;
        var answered = false;
        while (max - min > 1)
        {
            var works = false;
            for (var attempt = 0; attempt < MtuAttempts && !works; attempt++)
                works = await probe(current);
            answered |= works;
            if (works)
                min = current;
            else
                max = current;
            current = min + ((max - min) / 2);
        }

        return (min, max, answered);
    }

    private async Task<bool> ProbeMtuInAsync(TakionConnection takion, int size, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var probe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mtuProbe = probe;
        var id = ++_mtuRequestId;
        await takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Senkusha,
            SenkushaPayload = new SenkushaPayload
            {
                Command = SenkushaPayload.Types.Command.MtuCommand,
                MtuCommand = new SenkushaMtuCommand { Id = id, MtuReq = (uint)size, Num = 1 },
            },
        }.ToByteArray(), cancellationToken: cancellationToken);
        return await CompletesWithinAsync(probe.Task, timeout, cancellationToken);
    }

    private async Task<bool> ProbeMtuOutAsync(TakionConnection takion, int size, ushort attempt, TimeSpan timeout, CancellationToken cancellationToken)
    {
        _pingTag = (uint)RandomNumberGenerator.GetInt32(int.MaxValue);
        var pong = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pong = pong;
        try
        {
            await takion.SendRawAsync(BuildPing(0, attempt, _pingTag, size - IpUdpHeaderSize), cancellationToken);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.MessageSize)
        {
            // Larger than this computer's own link allows with "don't fragment" set.
            return false;
        }

        return await CompletesWithinAsync(pong.Task, timeout, cancellationToken);
    }

    private static Task SendClientMtuAsync(TakionConnection takion, uint id, bool state, int mtuReq, int mtuDown, CancellationToken cancellationToken) =>
        takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Senkusha,
            SenkushaPayload = new SenkushaPayload
            {
                Command = SenkushaPayload.Types.Command.ClientMtuCommand,
                ClientMtuCommand = new SenkushaClientMtuCommand { Id = id, State = state, MtuReq = (uint)mtuReq, MtuDown = (uint)mtuDown },
            },
        }.ToByteArray(), cancellationToken: cancellationToken);

    private static async Task<bool> CompletesWithinAsync(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(task, Task.Delay(timeout, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        return completed == task;
    }

    private static Task SendEchoAsync(TakionConnection takion, bool enable, CancellationToken cancellationToken) =>
        takion.SendMessageAsync(TakionDataType.Protobuf, new TakionMessage
        {
            Type = PayloadType.Senkusha,
            SenkushaPayload = new SenkushaPayload
            {
                Command = SenkushaPayload.Types.Command.EchoCommand,
                EchoCommand = new SenkushaEchoCommand { State = enable },
            },
        }.ToByteArray(), cancellationToken: cancellationToken);

    private static async Task WaitAsync(Task task, CancellationToken cancellationToken)
    {
        var completed = await Task.WhenAny(task, Task.Delay(ExpectTimeout, cancellationToken));
        cancellationToken.ThrowIfCancellationRequested();
        if (completed != task)
            throw new RemotePlayException(RemotePlayError.InvalidResponse, "Senkusha timed out.");
    }
}
