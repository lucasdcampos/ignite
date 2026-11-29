# 17. SCE RUDP

On an internet connection there is no TCP path to the console. Registration, the session
request and the ctrl channel, which use TCP port 9295 on a LAN, run instead over the punched
**ctrl path** ([hole punching](16-hole-punching.md)) using a small reliable-UDP protocol
called SCE RUDP. The HTTP-like requests and the ctrl messages themselves are unchanged.

## Order of the internet connection

1. Punch the ctrl path.
2. RUDP handshake, [registration over PSN](04-registration.md#registration-over-psn), finish.
3. RUDP handshake, [session request](05-session-request.md), finish.
4. RUDP handshake, [ctrl request](06-ctrl.md#ctrl-request); the ctrl channel then runs on the
   same path until the session ends.
5. When the ctrl channel has the session id, punch the data path.
6. [Senkusha](10-senkusha.md) on the data path socket.
7. Send the switch message (below) on the ctrl channel and wait for its acknowledgement.
8. [Stream connection](09-stream-connection.md) on the same data path socket.

Senkusha and the stream connection speak Takion exactly as on a LAN; only the socket differs
(the punched socket, connected to the console's selected data candidate, instead of ports
9297 and 9296).

## Frames

A datagram holds one or more frames back to back. Every frame starts with an 8-byte header:

| Offset | Size | Content |
|---|---|---|
| 0x00 | 2 | high 4 bits: flags (`0xC` in every client frame); low 12 bits: frame length including this header |
| 0x02 | 4 | constant `24 4F 24 4F` |
| 0x06 | 2 | frame type; its high byte is called the **subtype** below |
| 0x08 | length − 8 | data |

Bytes left after a frame form the next frame when there are at least 8 of them. Most frames'
data starts with a 2-byte big-endian **counter**.

| Type | Subtype | Name | Direction |
|---|---|---|---|
| `0x8030` | `0x80` | INIT request | client |
| `0xD000` | `0xD0` | INIT response | console |
| `0x9030` | `0x90` | COOKIE request | client |
| `0xA030` | `0xA0` | COOKIE response | console |
| `0x2030` | `0x20` | session message (an HTTP-like request follows as the next frame) | client |
| `0x0230` | `0x02` | data: counter, then payload | both |
| `0x1230` | `0x12` | data with acknowledgement, payload at data offset 8 | console |
| `0x2630` | `0x26` | data with acknowledgement, payload at data offset 6 | console |
| `0x2430` | `0x24` | acknowledgement | both |
| `0x242E` | `0x24` | acknowledgement (seen after the switch message) | console |
| `0xC000` | `0xC0` | FINISH | console |

In frames with acknowledgements (subtypes `0x12`, `0x24`, `0x26`, `0x36`), data bytes 2–3 hold
the acknowledged counter.

## Counters

- The client's **local counter** starts at a random value in `0x01FF..0x5FFE` and is a
  wrapping uint16. Each INIT, COOKIE, session message, data frame and switch message takes the
  current value and increments it. Acknowledgements carry the current value without
  incrementing it.
- The client's **remote counter** is the counter of the last frame received from the console
  plus one. It goes into the client's acknowledgements and session messages.
- The client also picks a random 32-bit **tag** once per RUDP instance (the ctrl path) and
  sends it in every INIT and COOKIE request.

The local counter is not reset between the registration, the session request and the ctrl
channel; they all use one RUDP instance.

The console, on the other hand, starts a new random counter on every handshake (seen on a PS5:
`0x48EC` for the registration, then `0xCE1E` for the session request). Detecting repeated
console data frames must therefore restart with each COOKIE response: comparing with a counter
from an earlier exchange drops real responses as repeats whenever the new counter falls in the
lower half of the 16-bit space.

## Handshake

Before each exchange (registration, session request, ctrl):

1. INIT request, data (14 bytes): `counter(2) 0B 01 01 00 01 00 tag(4) 05 82`.
2. INIT response: data of at least 8 bytes. Bytes from offset 8 on are the **cookie**.
3. COOKIE request, data: the same 14-byte layout (with the next counter), then the cookie.
4. COOKIE response. Its counter sets the remote counter.

Each request is sent up to 3 times, waiting 1 s for the response each time. Frames of other
types received while waiting are skipped.

## HTTP-like request and response

After the handshake the request (header block and body together) is sent as one datagram of
two frames:

1. session message `0x2030`, data `counter(2) remote_counter(2)`;
2. data frame `0x0230`, data `counter(2)` (the same value as frame 1) followed by the request.

The console answers with a data frame (subtype low nibble 2 or 6) whose data, after its
2-byte counter, is the whole response, header block and body. The request is retried like a
handshake step (3 times, 1 s).

The client then sends an acknowledgement and, for registration and the session request, waits
for FINISH (`0xC000`, 3 tries of 1 s). A missing FINISH is not an error. For the ctrl request
no FINISH follows: the channel stays open.

Acknowledgement data (6 bytes): `counter(2) remote_counter(2) 00 92`.

## Ctrl channel over RUDP

Ctrl messages keep their TCP format (8-byte header, encrypted payload,
[ctrl channel](06-ctrl.md)).

- **Sending:** each message is one data frame `0x0230`: `counter(2)` followed by the message.
  It is resent every 400 ms until the console acknowledges a counter greater than the
  message's (acknowledgements are cumulative), and dropped after 25 tries.
- **Receiving:** for each frame of a datagram, by subtype:
  - `0x02`, `0x12`, `0x26`, `0x36`: if it has an acknowledgement, apply it; acknowledge the
    frame; take the ctrl message from the data offset of its subtype (2 for `0x02` and
    `0x36`, 8 for `0x12`, 6 for `0x26`). The bytes from that offset form a ctrl message only
    when the header's payload size equals the bytes that follow it; otherwise the frame
    carries no ctrl message.
  - `0x24`: apply the acknowledgement only.
  - `0xC0`: the console closed the ctrl channel.
  - other subtypes: acknowledge; a ctrl message may start at data offset 4 (same size check).
- **Keep-alive:** once the console has sent its first heartbeat request, the client sends a
  heartbeat reply (`0x01FE`) at least every 4.95 s, not only in answer to requests.
- **Loss:** when nothing at all arrives for 10 s, the ctrl channel is considered gone.

Counter quirks observed in open source clients: on a PS5 the client's ctrl encryption counter
skips one value after the ctrl request, so the first ctrl message uses counter 6 instead of 5
(a PS5 accepted ctrl messages numbered this way); and the login passcode reply is encrypted
with the counter value before the one it takes (not yet exercised on a console).

## Switch to the stream connection

After senkusha, the client sends a data frame whose data is

```
counter(2) 00 00 00 10 00 0D 00 00 <16 random bytes>
```

that is, a ctrl message header for a 16-byte payload of type `0x000D`, followed by an
unencrypted random payload. The console answers with ctrl message `0x0034` (empty payload);
then the client starts the stream connection.
