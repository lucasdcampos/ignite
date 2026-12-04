# 15. PSN Remote Play session (internet connection)

Outside the console's network the client cannot discover or reach the console directly. PSN
introduces the two sides: the client creates a Remote Play session on PSN, asks the console
to join it, and the two exchange connection offers through PSN session messages. The offers
carry address candidates that both sides use to punch UDP paths through their NATs
([hole punching](16-hole-punching.md)). Everything after that goes directly between the
client and the console; PSN never carries stream data.

## Requirements

- The PSN account is a user on the console and Remote Play is enabled on the console
  (*Settings → System → Remote Play*).
- The console is on, or in rest mode with *Stay connected to the internet* enabled.
- The client has a PSN access token from the sign-in flow ([PSN account](02-psn-account.md)),
  obtained with a client device id (below). Access tokens expire (`expires_in`): Ignite reuses
  one until 5 minutes before it expires and then refreshes it, and every request of a session
  (leaving it included, which can happen hours later) asks for a currently valid token.
- No registration is needed beforehand: every internet connection registers again with keys
  that the session hands out ([registration over PSN](04-registration.md#registration-over-psn)).

## Client device id (DUID)

The sign-in that produces the token must include a `duid=<client duid>` query parameter in the
authorize URL. The client duid is the 16-character prefix `0000000700410080` followed by 16
random bytes as lowercase hex (48 characters in total). The same value can be kept for the
installation.

## Connection sequence

```
 Client                         PSN                              PS5
   |  1. refresh access token    |                                |
   |  2. push notification WS -->|                                |
   |  3. create session -------->|                                |
   |<--- created, member joined  |                                |
   |  4. start session (duid) -->|----- wake / remote play cmd -->|
   |<--- console joined, customData1 ----------------------------|
   |  5. OFFER / RESULT / ACCEPT  (ctrl path, via PSN messages)   |
   |<========= UDP hole punching: ctrl path ======================>|
   |  6. registration, session request, ctrl over SCE RUDP        |
   |  7. OFFER / RESULT / ACCEPT  (data path)                     |
   |<========= UDP hole punching: data path ======================>|
   |  8. senkusha, then Takion stream on the data path            |
   |  9. leave session --------->|                                |
```

Steps 5 to 8 are described in [hole punching](16-hole-punching.md) and [SCE RUDP](17-rudp.md).

All HTTP requests below send `Authorization: Bearer <access token>`. Request bodies are JSON
with `Content-Type: application/json; charset=utf-8`.

## 1. Console list (optional)

```
GET https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/clients?platform=PS5&includeFields=device&limit=10&offset=0
Accept-Language: jp
```

The response is `{"clients": [...]}`. Each client has:

| Field | Content |
|---|---|
| `duid` | Console device unique id: 64 hex characters (32 bytes) |
| `device.name` | Console name |
| `device.enabledFeatures` | Array of strings; contains `remotePlay` when Remote Play is enabled |

The console duid identifies the console in every later step.

## 2. Push notification channel

Look up the notification server:

```
GET https://mobile-pushcl.np.communication.playstation.net/np/serveraddr?version=2.1&fields=keepAliveStatus&keepAliveStatusType=3
```

The response JSON has `fqdn`. Open a WebSocket to `wss://<fqdn>/np/pushNotification` with
the sub-protocol `np-pushpacket` and these headers:

```
Authorization: Bearer <access token>
User-Agent: WebSocket++/0.8.2
X-PSN-APP-TYPE: REMOTE_PLAY
X-PSN-APP-VER: RemotePlay/1.0
X-PSN-KEEP-ALIVE-STATUS-TYPE: 3
X-PSN-OS-VER: Windows/10.0
X-PSN-PROTOCOL-VERSION: 2.1
X-PSN-RECONNECTION: false
```

The client sends a WebSocket ping every 5 s and answers pings. Every text or binary frame is
one JSON notification whose `dataType` names its kind:

| `dataType` | Meaning |
|---|---|
| `psn:sessionManager:sys:remotePlaySession:created` | Our session was created; `/to/onlineId` is the user's online id |
| `psn:sessionManager:sys:rps:members:created` | A member joined; `/body/data/members/0/deviceUniqueId` is its duid |
| `psn:sessionManager:sys:rps:customData1:updated` | The console published `customData1` (`/body/data/customData1`) |
| `psn:sessionManager:sys:rps:sessionMessage:created` | A session message; `/body/data/sessionMessage/payload` |
| `psn:sessionManager:sys:rps:members:deleted` | A member left |
| `psn:sessionManager:sys:remotePlaySession:deleted` | The session ended; `/body/data/sessionId` |

The channel must be open before the session is created, because the session is bound to it
through the push context id.

## 3. Create the session

Generate a random UUIDv4 (lowercase) as the **push context id**, then:

```
POST https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions

{"remotePlaySessions":[{"members":[{"accountId":"me","deviceUniqueId":"me","platform":"me","pushContexts":[{"pushContextId":"<push context id>"}]}]}]}
```

From the response take `/remotePlaySessions/0/sessionId` (a 36-character UUID) and
`/remotePlaySessions/0/members/0/accountId` (the numeric account id, as a string or a
number). Then wait up to 30 s for both the `remotePlaySession:created` and the
`members:created` notifications.

Later requests about the session send `X-PSN-SESSION-MANAGER-SESSION-IDS: <session id>`
where noted.

## 4. Start Remote Play on the console

The client picks two 16-byte random values, **data1** and **data2**, and sends:

```
POST https://web.np.playstation.com/api/cloudAssistedNavigation/v2/users/me/commands
User-Agent: RpNetHttpUtilImpl

{"commandDetail":{"commandType":"remotePlay","duid":"<console duid>","messageDestination":"SQS","parameters":{"initialParams":"<initial params>"},"platform":"PS5"}}
```

`<console duid>` is lowercase hex. `<initial params>` is a JSON string (escaped inside the
outer JSON) of:

```
{"accountId":<account id as a number>,"roomId":0,"sessionId":"<session id>","clientType":"Windows","data1":"<base64 data1>","data2":"<base64 data2>"}
```

This wakes the console from rest mode if needed. Wait up to 30 s for:

- `members:created` whose `deviceUniqueId` equals the console duid (the console joined), and
- `customData1:updated`. `customData1` is 32 characters: base64-decode it, then base64-decode
  the result again, and keep the first 16 bytes (up to 4 extra bytes have been seen and are
  ignored).

If nothing arrives in time the console is off, disconnected from the internet, or does not
have Remote Play enabled for this account.

data1, data2 and customData1 feed the [registration over PSN](04-registration.md#registration-over-psn).

## 5. Session messages

The client sends a session message with:

```
POST https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions/<session id>/sessionMessage

{"channel":"remote_play:1","payload":"ver=1.0, type=text, body=<body>","to":[{"accountId":"<account id>","deviceUniqueId":"<console duid>","platform":"PS5"}]}
```

Messages from the console arrive as `sessionMessage:created` notifications. Their `payload`
string has the same `ver=1.0, type=text, body=<body>` form; the body is everything after
`body=`. The body format (`OFFER`, `RESULT`, `ACCEPT`, `TERMINATE`) is described in
[hole punching](16-hole-punching.md#session-message-body).

## 6. Leave the session

When the stream ends (or the connection fails after step 3):

```
DELETE https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions/<session id>/members/me
```

then wait up to 3 s for `members:deleted` or `remotePlaySession:deleted` and close the
WebSocket.

## Optional: session view

`GET https://web.np.playstation.com/api/sessionManager/v1/remotePlaySessions?view=v1.0`
with `X-PSN-SESSION-MANAGER-SESSION-IDS` returns the session and its members. It is only
useful for diagnostics.
