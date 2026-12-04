# 10. Senkusha network probe

Before the stream connection, the client measures round-trip time and path MTU with a
short-lived, unencrypted Takion connection to UDP port **9297** using Takion **version 7**.
The results go into the launch spec (`network.mtu`, `network.rtt`) and size the `BIG`
fragments.

The socket has "don't fragment" set so that oversized probes are dropped instead of
fragmented.

On an internet connection senkusha runs on the punched data path socket instead of a socket
to port 9297, and that socket stays open afterwards for the stream connection
([SCE RUDP](17-rudp.md#order-of-the-internet-connection)).

## Flow

1. Takion handshake (see [Takion](07-takion.md#handshake)).
2. `TAKIONPROTOCOLREQUEST` with `supported_takion_versions = [9]`; wait for
   `TAKIONPROTOCOLREQUESTACK`.
3. `BIG` with `client_version = 9` and empty `session_key`, `launch_spec` and
   `encrypted_key`; wait for `BANG`.
4. RTT test (below).
5. MTU-in and MTU-out tests (below).
6. `DISCONNECT`, close.

Each wait times out after 5 s, except the MTU tests' own (below). If the probe fails, falling back to `mtu = 1454` and
`rtt = 1 ms` is reasonable on a LAN. Over the internet Ignite falls back to `rtt = 30 ms`,
a typical internet round trip, with the same MTU.

## Messages

`SenkushaPayload` (field 14 of `TakionMessage`, type `SENKUSHA = 12`):

| # | Field | Type |
|---|---|---|
| 1 | `command` | enum: `ECHO_COMMAND 0`, `MTU_COMMAND 1`, `BANDWIDTH_COMMAND 3`, `CLIENT_MTU_COMMAND 4` (required) |
| 2 | `echo_command` | `{ 1 state bool }` |
| 3 | `mtu_command` | `{ 1 id uint32, 2 mtu_req uint32, 3 mtu_sent uint32, 4 num uint32, 5 send_delay uint32, 6 delta uint32 }` (`id`, `mtu_req` required) |
| 4 | `bandwidth_command` | not used |
| 5 | `client_mtu_command` | `{ 1 id uint32, 2 mtu_req uint32, 3 state bool, 4 mtu_down uint32 }` (first three required) |

`TakionProtocolRequestPayload` (field 31): `1 supported_takion_versions repeated uint32`.
`TakionProtocolRequestAckPayload` (field 32): `1 takion_protocol_version uint32`.

Senkusha commands are sent as DATA chunks; the client waits for the matching DATA_ACK
before continuing.

## RTT test

1. Send `ECHO_COMMAND { state = true }`.
2. Ten times: send a raw Takion v7 audio-type packet ("ping") with codec `0xFF`,
   `frame_index` = test index, `unit_index` = ping index, units total `0x800`, total
   datagram size `0x224`, zero padded, with a random 32-bit tag at offset 4 of the data
   area. The console echoes it back ("pong"). Match the tag, measure the time. Wait at
   most 1 s per ping.
3. Send `ECHO_COMMAND { state = false }`.
4. RTT = mean of the successful pings. At least one must succeed.

## MTU tests

Sizes are IP packet sizes: 28 bytes of IPv4 + UDP headers plus the datagram. Search range
576–1454, 3 attempts per size, per-attempt timeout = `5 × RTT` clamped to 5–500 ms. The
probes are sent with the IP "don't fragment" flag, so a size the path cannot carry is lost
instead of fragmented.

Both tests use the same binary search: `min = 576`, `max = 1454`, `cur` = the starting size.
While `max − min > 1`: try `cur` up to 3 times; on success `min = cur`, otherwise
`max = cur`; then `cur = min + (max − min) / 2`. The result is `min`.

- **MTU in** (console → client), starting at 1454. Each attempt takes the next request id
  (1, 2, 3, ...) and sends `MTU_COMMAND { id, mtu_req = cur, num = 1 }`. The console answers
  with a v7 **video** AV packet of that size whose frame index is the request id; its arrival
  means the size works. Packets with another frame index belong to earlier attempts.
- **MTU out** (client → console), starting at `mtu_in`:
  1. Send `CLIENT_MTU_COMMAND { id = 1, state = true, mtu_req = mtu_in, mtu_down = mtu_in }`
     and wait (5 s) for the console's `CLIENT_MTU_COMMAND` with `id = 1`. `MTU_COMMAND`s that
     still arrive meanwhile are ignored.
  2. Binary search with RTT pings (the v7 audio packet above, attempt number as ping index,
     a fresh tag each attempt) padded to `cur − 28` bytes. The echoed ping means the size
     works.
  3. Send `CLIENT_MTU_COMMAND { id = 2, state = false, mtu_req = max, mtu_down = mtu_in }`.

Ignite keeps the defaults (1454) when no `MTU_COMMAND` was answered at all, and uses
`mtu_in` as `mtu_out` when the console does not confirm step 1, so a console that does not
take part in the tests streams as before. The results go into the launch spec (`network.mtu`
is `mtu_in`) and the `BIG` message is split into chunks of at most `min(mtu_in, mtu_out) − 50`
bytes ([stream connection](09-stream-connection.md)).

The exchange above follows a client that is known to run these tests against PS5 consoles,
on a LAN and on the punched data path; Ignite has not yet run them against a console.

## Takion v7 AV header

Used only by senkusha probes. Same field order as v12 (see [Video](11-video.md)) but the
fixed part is 0x12 bytes, plus 3 bytes for video packets and 3 more when the NALU-info flag
is set.
