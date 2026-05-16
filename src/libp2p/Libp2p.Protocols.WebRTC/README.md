# Libp2p.Protocols.WebRTC

WebRTC transport protocol for libp2p, enabling peer-to-peer communication in browser-based environments and NAT-restricted networks.

## Features

- WebRTC transport compatible with libp2p transport interface
- Support for `/webrtc` and `/webrtc-direct` multiaddresses
- WebSocket-based signaling integration
- ICE candidate handling
- SDP offer/answer exchange

## Installation

```bash
dotnet add package Nethermind.Libp2p.Protocols.WebRTC
```

## Usage

```csharp
using Nethermind.Libp2p;

// Add WebRTC to protocol stack
var host = new Libp2pHostBuilder()
    .WithTransport<WebRtcProtocol>()
    .Build();
```

## Multiaddresses

- `/ip4/1.2.3.4/tcp/443/ws/p2p/QmPeerID/webrtc` - WebRTC over WebSocket
- `/dns/example.com/tcp/443/wss/p2p/QmPeerID/webrtc` - WebRTC over WebSocket Secure
- `/p2p/QmPeerID/webrtc-direct` - Direct WebRTC (ICE-lite)

## License

MIT