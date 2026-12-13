---
sidebar_label: KCP transport (experimental)
sidebar_position: 4
description: How to enable the optional KCP/UDP transport next to the default TCP transport, and what its limitations are.
---

# KCP transport (experimental)

OpenMU normally accepts game clients over TCP. The server additionally contains an
experimental KCP transport over UDP, which can be enabled for clients that
support it. **TCP stays the default and the fallback**; the original Season 6
client and MuMain continue to use it.

KCP is a reliable ARQ protocol over UDP. It is not a complete transport: this
implementation keeps the existing packet framing, encryption and game logic,
and only replaces the byte-stream transport beneath `Connection`.

## Enabling it

The transport is configured with the `OPENMU_KCP_PORTS` environment variable. It
contains a semicolon- or comma-separated list of `serverId:port` entries:

```text
OPENMU_KCP_PORTS=1:55901;2:55902
```

The value is read when a game server is initialized, in both the standalone
startup host and the Dapr game server host. If a server id has no entry, no KCP
listener is created for it. Restart the host after changing the variable.

The KCP listener uses the first configured endpoint of the game server for the
client version and encryption. It is **not** advertised through the connect
server: the stock client always opens a TCP connection, so advertising a UDP port
would break it. A KCP-capable client has to know the UDP port out of band or
through its own server-list logic.

## What is reused

The KCP listener creates a `KcpSession` which implements `IDuplexPipe`. The
existing `Connection` then applies the same

* 3-byte packet header and length framing,
* client-version-specific encryption and packet twisting,
* packet handlers and game logic

as for TCP. KCP only carries the ordered byte stream. Because KCP works on
messages and the game protocol is a stream, received KCP messages are written
into an input pipe and outgoing chunks are sent as KCP messages.

## Limitations and security

This is a foundation for a future transport, not production-hardened:

* **No handshake or authentication at the transport level.** Any UDP endpoint
  which sends a syntactically valid KCP segment creates a session. Authenticate
  the client through the normal login flow and add a session token/cookie before
  exposing this to the internet.
* **UDP attack surface.** Source spoofing, reflection and floods are easier than
  with TCP. Rate-limit new sessions and add a handshake cookie before production
  use.
* **No congestion-control tuning.** The session uses `SetNoDelay(1, 10, 2, true)`
  (turbo mode) and does not implement adaptive congestion control. It can be
  unfair on a congested link.
* **No connection migration.** A NAT rebinding or a mobile network change ends
  the session; a session without incoming datagrams for five minutes is closed.
* **UDP has to be exposed separately.** The connect server still advertises the
  TCP port, so the KCP UDP port has to be opened in the firewall, Docker or
  Kubernetes setup as well.
* **Single client version.** The listener uses the first endpoint of the server.
  Multiple endpoints would need their own KCP ports.
* **Not advertised in the server list.** A client must be configured for the UDP
  port. Tooling such as the packet analyzer and TCP proxies does not understand
  the transport.
* **No metrics/capture integration yet.** The existing `Connection` metrics and
  packet capture sinks work on the decrypted stream, but the UDP layer has no
  own observability.

## Testing

The transport core is covered by `KcpTransportTests` in
`tests/MUnique.OpenMU.Network.Tests`: it starts a UDP listener, connects a second
KCP session over loopback and verifies that a byte stream is transferred in both
directions.

## Future work

Before this can be enabled for players:

1. Add a handshake with a short-lived token/cookie and rate limits.
2. Make the port a proper configuration value of `GameServerEndpoint` (with an
   EF migration and admin-panel field) instead of an environment variable.
3. Add KCP-aware metrics, logging and packet capture.
4. Add a server-list entry or an extension field for clients that can choose the
   transport.
5. Tune the KCP parameters for the actual packet sizes and measure loss/latency
   against TCP before making it the default for any client.
