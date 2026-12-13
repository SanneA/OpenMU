# KCP transport (experimental)

This directory contains the KCP core which is used by the optional UDP transport of
the game server.

The files `Kcp.cs`, `Segment.cs`, `Pool.cs`, `Utils.cs` and `AckItem.cs` are vendored
from [kcp2k](https://github.com/MirrorNetworking/kcp2k), a C# port of
[skywind3000/kcp](https://github.com/skywind3000/kcp). They are licensed under the
MIT license; see [LICENSE](LICENSE).

Only the namespace was changed (`kcp2k` → `MUnique.OpenMU.Network.Kcp`), the files
were marked `#nullable disable` to keep the vendored code unchanged, and a file
header was added. The UDP session and listener around the core
(`KcpSession.cs`, `KcpUdpListener.cs`) are OpenMU code.

KCP is an experimental transport and is **disabled by default**. TCP remains the
transport for the original game clients.
