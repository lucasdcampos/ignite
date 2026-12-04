using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ignite.Protocol.Punch;

/// <summary>A punched UDP path: a socket connected to the console's selected candidate.</summary>
public sealed record PunchedPath(Socket Socket, IPEndPoint Console, IPAddress LocalAddress);

/// <summary>
/// Negotiates one UDP path with the console: OFFER, connectivity checks, ACCEPT
/// (docs/protocol/16-hole-punching.md#per-path-exchange).
/// </summary>
public sealed partial class PathPuncher
{
    private const int OfferNatType = 2;
    private const int MaxCheckRounds = 20;
    private const int MaxDerivedCandidates = 3;
    private const int PredictedPorts = 8;
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckStep = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxAnswering = TimeSpan.FromSeconds(10);

    private readonly IReadOnlyList<DnsEndPoint> _stunServers;
    private readonly Func<IPAddress> _localAddress;
    private readonly ILogger _logger;

    public PathPuncher(ILogger? logger = null)
        : this(StunClient.DefaultServers, LocalRoute.Address, logger)
    {
    }

    internal PathPuncher(IReadOnlyList<DnsEndPoint> stunServers, Func<IPAddress> localAddress, ILogger? logger = null)
    {
        _stunServers = stunServers;
        _localAddress = localAddress;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<PunchedPath> PunchAsync(PunchSession session, CancellationToken cancellationToken = default)
    {
        var socket = CreateSocket();
        try
        {
            var local = await GatherCandidatesAsync(socket, cancellationToken);
            LogClientCandidates(_logger, new CandidateList(local.All));

            var offer = await session.WaitForAsync(m => m.Action == PunchAction.Offer && m.Request is not null, MessageTimeout, "a connection offer", cancellationToken);
            var consoleRequest = offer.Request!;
            LogConsoleCandidates(_logger, new CandidateList(consoleRequest.Candidates));
            var ids = new PunchIds(session.ClientHashedId, session.ClientSid, consoleRequest.LocalHashedId, (ushort)consoleRequest.Sid);

            var offerId = session.NextRequestId();
            await session.SendAsync(new PunchMessage(PunchAction.Offer, offerId, 0,
                new ConnectionRequest(session.ClientSid, consoleRequest.Sid, OfferNatType, local.All, session.ClientHashedId)), cancellationToken);
            await session.WaitForAsync(m => m.Action == PunchAction.Result && m.RequestId == offerId, MessageTimeout, "the acknowledgement of the offer", cancellationToken);

            PunchCandidate selected;
            try
            {
                selected = await CheckCandidatesAsync(socket, ids, consoleRequest.Candidates, cancellationToken);
            }
            catch (RemotePlayException e) when (e.Error == RemotePlayError.NatTraversalFailed)
            {
                LogNoAnswer(_logger);
                throw;
            }

            LogSelected(_logger, selected.Type, selected.EndPoint);
            await socket.ConnectAsync(selected.EndPoint, cancellationToken);

            using var accepted = new CancellationTokenSource();
            var answering = AnswerChecksAsync(socket, ids, selected.EndPoint, accepted.Token, cancellationToken);

            var mapped = selected.Type == CandidateType.Local || IsPrivate(selected.Address) ? local.Local : local.Static;
            await session.SendAsync(new PunchMessage(PunchAction.Accept, session.NextRequestId(), 0,
                new ConnectionRequest(session.ClientSid, consoleRequest.Sid, 0,
                    [selected with { MappedAddress = mapped.Address, MappedPort = mapped.Port }], [])), cancellationToken);
            var consoleAccept = await session.WaitForAsync(m => m.Action == PunchAction.Accept, MessageTimeout, "the acceptance of the path", cancellationToken);
            await session.SendAsync(PunchMessage.Acknowledge(consoleAccept.RequestId), cancellationToken);

            await accepted.CancelAsync();
            await answering;
            return new PunchedPath(socket, selected.EndPoint, local.Local.Address);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static Socket CreateSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {
            // SIO_UDP_CONNRESET off: an ICMP "port unreachable" from one candidate must not
            // fail the receives that wait for the others.
            socket.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
        }

        socket.Bind(new IPEndPoint(IPAddress.Any, 0));
        return socket;
    }

    internal async Task<LocalCandidates> GatherCandidatesAsync(Socket socket, CancellationToken cancellationToken)
    {
        var port = ((IPEndPoint)socket.LocalEndPoint!).Port;
        var lan = new PunchCandidate(CandidateType.Local, new IPEndPoint(_localAddress(), port));

        // All servers are resolved and asked at once; port prediction needs the first two
        // answers in the order the requests left the socket.
        var servers = (await Task.WhenAll(_stunServers.Select(server => ResolveAsync(server, cancellationToken))))
            .OfType<IPEndPoint>()
            .ToList();
        var mapped = (await StunClient.QueryAllAsync(socket, servers, cancellationToken)).OfType<IPEndPoint>().Take(2).ToList();

        if (mapped.Count == 0)
            return new LocalCandidates([lan], lan, lan);

        var last = mapped[^1];
        IEnumerable<int> stunPorts = mapped.Count == 2 && mapped[0].Port != last.Port
            ? Enumerable.Range(1, PredictedPorts).Select(k => WrapPort(last.Port + (k * (last.Port - mapped[0].Port))))
            : last.Port == port ? [] : [last.Port];
        var stun = stunPorts.Select(p => new PunchCandidate(CandidateType.Stun, new IPEndPoint(last.Address, p)));
        var publicCandidate = new PunchCandidate(CandidateType.Static, new IPEndPoint(last.Address, port));
        return new LocalCandidates([.. stun, publicCandidate, lan], lan, publicCandidate);
    }

    internal static async Task<PunchCandidate> CheckCandidatesAsync(Socket socket, PunchIds ids, IReadOnlyList<PunchCandidate> consoleCandidates, CancellationToken cancellationToken)
    {
        var targets = consoleCandidates.Where(c => c.Address.AddressFamily == AddressFamily.InterNetwork).ToList();
        var requestId = RandomNumberGenerator.GetBytes(PunchCheck.RequestIdSize);
        var request = PunchCheck.BuildRequest(ids, requestId);
        var derived = 0;
        var buffer = new byte[PunchCheck.Size + 64];

        async Task SendToAllAsync()
        {
            foreach (var target in targets)
                await SendToAsync(socket, request, target.EndPoint, cancellationToken);
        }

        await SendToAllAsync();
        for (var round = 1; ;)
        {
            SocketReceiveFromResult result;
            using (var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                step.CancelAfter(CheckStep);
                try
                {
                    result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), step.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (round++ >= MaxCheckRounds)
                        throw new RemotePlayException(RemotePlayError.NatTraversalFailed, "No console candidate answered the connectivity checks.");
                    await SendToAllAsync();
                    continue;
                }
            }

            var datagram = buffer.AsSpan(0, result.ReceivedBytes);
            var source = (IPEndPoint)result.RemoteEndPoint;
            var known = targets.Find(t => t.EndPoint.Equals(source));
            if (PunchCheck.IsResponse(datagram) && PunchCheck.RequestId(datagram).SequenceEqual(requestId))
                return known ?? new PunchCandidate(CandidateType.Derived, source);
            if (!PunchCheck.IsRequest(datagram))
                continue;

            await SendToAsync(socket, PunchCheck.BuildResponse(ids, datagram, source), source, cancellationToken);
            if (known is null && derived < MaxDerivedCandidates)
            {
                derived++;
                targets.Add(new PunchCandidate(CandidateType.Derived, source));
                await SendToAsync(socket, request, source, cancellationToken);
            }
        }
    }

    // Requests from the console keep coming for a moment after the path is selected; it
    // expects answers until both sides have accepted.
    private static async Task AnswerChecksAsync(Socket socket, PunchIds ids, IPEndPoint console, CancellationToken accepted, CancellationToken cancellationToken)
    {
        var buffer = new byte[PunchCheck.Size + 64];
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < MaxAnswering.TotalMilliseconds)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            quiet.CancelAfter(QuietPeriod);
            try
            {
                var received = await socket.ReceiveAsync(buffer, SocketFlags.None, quiet.Token);
                if (PunchCheck.IsRequest(buffer.AsSpan(0, received)))
                    await socket.SendAsync(PunchCheck.BuildResponse(ids, buffer.AsSpan(0, received), console), SocketFlags.None, cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (accepted.IsCancellationRequested)
                    return;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
            {
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Client candidates: {Candidates}")]
    private static partial void LogClientCandidates(ILogger logger, CandidateList candidates);

    [LoggerMessage(Level = LogLevel.Information, Message = "Console candidates: {Candidates}")]
    private static partial void LogConsoleCandidates(ILogger logger, CandidateList candidates);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No console candidate answered the connectivity checks")]
    private static partial void LogNoAnswer(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Selected console candidate {Type} {EndPoint}")]
    private static partial void LogSelected(ILogger logger, CandidateType type, IPEndPoint endPoint);

    private static async Task SendToAsync(Socket socket, byte[] datagram, IPEndPoint target, CancellationToken cancellationToken)
    {
        try
        {
            await socket.SendToAsync(datagram, SocketFlags.None, target, cancellationToken);
        }
        catch (SocketException)
        {
            // An unreachable candidate (no route, wrong address family) is simply skipped.
        }
    }

    private static async Task<IPEndPoint?> ResolveAsync(DnsEndPoint server, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(server.Host, AddressFamily.InterNetwork, cancellationToken);
            return addresses.Length == 0 ? null : new IPEndPoint(addresses[0], server.Port);
        }
        catch (SocketException)
        {
            return null;
        }
    }

    private static int WrapPort(int port) => port switch
    {
        > ushort.MaxValue => 1024 + (port - ushort.MaxValue - 1),
        < 1024 => ushort.MaxValue - (1023 - port),
        _ => port,
    };

    internal static bool IsPrivate(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return address.AddressFamily == AddressFamily.InterNetwork
            && (bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and < 32) || (bytes[0] == 192 && bytes[1] == 168));
    }

    /// <summary>Formats candidates for the log only when the line is written.</summary>
    private readonly record struct CandidateList(IEnumerable<PunchCandidate> Candidates)
    {
        public override string ToString() => string.Join(", ", Candidates.Select(c => $"{c.Type} {c.EndPoint}"));
    }

    internal sealed record LocalCandidates(IReadOnlyList<PunchCandidate> All, PunchCandidate Local, PunchCandidate Static);
}
