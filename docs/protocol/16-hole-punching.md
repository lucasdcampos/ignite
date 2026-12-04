# 16. Hole punching

Once the console has joined the PSN session ([PSN session](15-psn-session.md)), the client
and the console open two UDP paths to each other, one after the other:

1. the **ctrl path**, which carries registration, the session request and the ctrl channel
   over [SCE RUDP](17-rudp.md);
2. the **data path**, which carries senkusha and the Takion stream connection.

Each path uses its own client UDP socket and is negotiated the same way: both sides publish
address candidates in an `OFFER`, then probe each other's candidates until a probe gets an
answer. The NATs on both sides see outgoing packets first, so the probes from the other side
are let in as replies.

The data path is negotiated after the ctrl channel has received the session id (see
[SCE RUDP](17-rudp.md#order-of-the-internet-connection)).

## Session identifiers

For the whole PSN session the client chooses:

| Name | Size | Content |
|---|---|---|
| client sid | uint16 | random |
| client hashed id | 20 bytes | random |

The console sends its own sid and hashed id in its `OFFER`. Request ids (`reqId`) are
integers chosen by the client, unique and increasing within the session, starting at 1.

## Session message body

Session messages carry a JSON body inside the PSN envelope:

```
{"action":"<action>","reqId":<int>,"error":<int>,"connRequest":<connRequest>}
```

| Action | Use |
|---|---|
| `OFFER` | Publishes the sender's candidates for the next path |
| `RESULT` | Acknowledges the message with the same `reqId`; `error` 0, `connRequest` `{}` |
| `ACCEPT` | Names the candidate the sender connected to |
| `TERMINATE` | The console gave up; the connection fails |

`connRequest` fields:

| Field | Type | Content |
|---|---|---|
| `sid` | int | Sender's sid |
| `peerSid` | int | Receiver's sid (0 while unknown) |
| `skey` | string | base64 of 16 bytes; the client sends zeros |
| `natType` | int | The client sends 2 in `OFFER`, 0 in `ACCEPT` |
| `candidate` | array | Candidates, see below |
| `defaultRouteMacAddr` | string | Colon-separated MAC (`aa:bb:cc:dd:ee:ff`); the client sends `""` |
| `localPeerAddr` | object | Client: `{"accountId":"<account id>","platform":"REMOTE_PLAY"}`. Console: `PROSPERO` for a PS5 |
| `localHashedId` | string | base64 of the sender's 20-byte hashed id; `""` in the client's `ACCEPT` |

A candidate is:

```
{"type":"<STATIC|LOCAL|STUN|DERIVED>","addr":"<ip>","mappedAddr":"<ip>","port":<int>,"mappedPort":<int>}
```

Quirk: the console sometimes sends `localPeerAddr` with no value at all (`"localPeerAddr":,`),
which is not valid JSON. A parser must accept it as an empty object. The client's own messages
must be plain JSON in the field order above.

Every `OFFER` received from the console must be answered with a `RESULT` with its `reqId`,
including extra or repeated offers that arrive while the client is busy.

A PS5 resends an `OFFER` with the same `reqId` (seen with the ctrl path's offer while the client
was still negotiating that path). The resend is answered again but is not a new offer: taking
it for the data path would check the ctrl path's port, which no longer answers. The data path's
offer has its own `reqId`.

## Per-path exchange

1. Create a UDP socket bound to any local port and gather the client candidates for it
   (below).
2. Wait (up to 30 s) for the console's `OFFER`. Take its `sid` and `localHashedId`, and answer
   it with `RESULT`.
3. Send the client `OFFER` and wait for the `RESULT` that carries its `reqId`.
4. Run the connectivity checks against the console's candidates (below). The first candidate
   that answers is selected, and the socket is connected to it.
5. Send `ACCEPT` with a single candidate: the selected console candidate with `mappedAddr` and
   `mappedPort` set to the client address the console should use: the client's `LOCAL`
   candidate when the selected candidate is `LOCAL` or a private address, otherwise the
   client's `STATIC` candidate.
6. Wait for the console's `ACCEPT` and answer it with `RESULT`.
7. Keep answering the console's check requests on the socket until 1 s passes without one.

For the ctrl path, the selected candidate's address and port become the console's address
and ctrl port for the rest of the connection (the `Host` header of the session request and
ctrl request uses them).

## Client candidates

| Type | `addr` / `port` | When |
|---|---|---|
| `STUN` | public address and port seen by a STUN server for this socket | when STUN answered and the port differs from the local port |
| `STATIC` | public address, local port of the socket | when the public address is known (STUN, or a UPnP gateway's external address) |
| `LOCAL` | the client's address on its LAN, local port of the socket | always |

`mappedAddr` is `0.0.0.0` and `mappedPort` 0 in the client's `OFFER`. They are listed in the
order `STUN` candidates, `STATIC`, `LOCAL`.

The LAN address is the IPv4 address of the interface that routes to the internet. A client
that adds a UPnP UDP port mapping (external port = local port) can publish the gateway's
external address as `STATIC`; that is optional.

### Port prediction

Some NATs give a new public port to every destination. The client can detect this by asking
two or more STUN servers from the same socket and comparing the mapped ports:

- same port each time: endpoint-independent mapping; one `STUN` candidate is enough;
- ports growing by a constant step: publish several `STUN` candidates at the next expected
  ports (`last + k * step`);
- ports without a pattern: the path may still work when the console's NAT is permissive. A
  client may publish a range of guesses around the last mapped port and send probes from
  many extra sockets (with a low IP TTL, e.g. 2, so they open NAT mappings without reaching
  the console) to raise the odds of a match.

When both NATs allocate unpredictable ports, hole punching fails and only a relay can help
([console sharing](../architecture.md#console-sharing)).

### STUN

A standard STUN binding request ([RFC 5389](https://www.rfc-editor.org/rfc/rfc5389)): a
20-byte header with type `0x0001`, length 0, magic cookie `0x2112A442` and a random 12-byte
transaction id. The response (type `0x0101`, same transaction id) carries the mapped address
in `XOR-MAPPED-ADDRESS` (`0x0020`, port XOR `0x2112`, IPv4 address XOR the magic cookie) or,
from older servers, `MAPPED-ADDRESS` (`0x0001`). Any public STUN server works, for example
`stun.l.google.com:19302`. The request is sent from the socket being punched, so the mapping
it reveals is the one the console will reach.

Ignite resolves its four servers in parallel, sends one request to each from the socket in
list order and waits up to 2 s for all answers at once, matching them by transaction id; the
first two answers, in the order their requests were sent, feed port prediction. Asking the
servers one after the other would add a full timeout for every server that is down, on each of
the two paths.

## Connectivity checks

Checks are 88-byte UDP datagrams exchanged on the path's socket:

| Offset | Size | Request | Response |
|---|---|---|---|
| 0x00 | 4 | `06 00 00 00` | `07 00 00 00` |
| 0x04 | 32 | sender's hashed id (20 bytes, then zeros) | same |
| 0x24 | 32 | receiver's hashed id (20 bytes, then zeros) | same |
| 0x44 | 2 | sender's sid, big-endian | same |
| 0x46 | 2 | receiver's sid, big-endian | same |
| 0x48 | 3 | zero | zero |
| 0x4B | 5 | request id, random | copied from the request being answered |
| 0x50 | 4 | zero | sender sid ‖ receiver sid, XOR the receiver's IPv4 address as seen by the sender |
| 0x54 | 2 | zero | sender sid, XOR the receiver's port as seen by the sender |
| 0x56 | 2 | zero | zero |

All other bytes are zero. The address fields of a response let the receiver learn its own
public address, like STUN's `XOR-MAPPED-ADDRESS`.

The client:

1. Sends one request to every console candidate.
2. Waits in steps of 0.5 s. When a step passes without any datagram and no response has been
   received yet, it sends the requests again, up to 20 times (about 10 s).
3. On a **response** whose request id matches, selects the candidate it came from.
4. On a **request** from the console, answers it with a response sent to the request's source.
   If the source is not one of the console's candidates, it is a new peer-reflexive
   candidate (type `DERIVED`, up to 3 are kept): the client also sends its own request to it.
5. Fails when no response arrives in time.

Requests from the console keep arriving for a moment after a candidate is selected; the client
answers them (step 7 of the per-path exchange).

## NAT behavior

- Works when at least one side has an endpoint-independent mapping, or a predictable one.
- Strict NATs on both sides (both symmetric, or carrier-grade NAT with random ports on both
  sides) usually fail. The client reports this as a NAT problem rather than as a console
  problem.
