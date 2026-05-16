// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Net.WebSockets;
using System.Text;
using Nethermind.Libp2p.Core;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core.Enums;
using Nethermind.Libp2p.Core.Utils;

namespace Nethermind.Libp2p.Protocols;

public class WebRtcProtocol : ITransportProtocol
{
    private readonly ILogger<WebRtcProtocol>? _logger;
    private readonly ISignalingClientFactory _signalingFactory;

    public string Id => "webrtc";

    public WebRtcProtocol(ILoggerFactory? loggerFactory = null, ISignalingClientFactory? signalingFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<WebRtcProtocol>();
        _signalingFactory = signalingFactory ?? new SignalingClientFactory(loggerFactory);
    }

    public static Multiaddress[] GetDefaultAddresses(PeerId peerId)
    {
        return [];
    }

    public static bool IsAddressMatch(Multiaddress addr)
    {
        return addr.Has<Webrtc>() || addr.Has<WebrtcDirect>();
    }

    public async Task ListenAsync(ITransportContext context, Multiaddress listenAddr, CancellationToken token)
    {
        _logger?.LogDebug("WebRTC listening on {Address}", listenAddr);

        Uri? signalingUri = GetSignalingUri(listenAddr);
        if (signalingUri is null)
        {
            throw new Exception("WebRTC listen requires signaling server address (ws/wss)");
        }

        using WebSocket server = CreateWebSocketServer(signalingUri);
        context.ListenerReady(listenAddr);
        context.Activity?.AddEvent(new ActivityEvent("ready"));

        await AcceptConnectionsAsync(server, context, token);
    }

    private async Task AcceptConnectionsAsync(WebSocket server, ITransportContext context, CancellationToken token)
    {
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(token);

        while (server.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            try
            {
                WebSocket receiver = await server.AcceptAsync(cts.Token);
                _ = HandleIncomingConnection(receiver, context, cts.Token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Error accepting WebRTC connection");
            }
        }
    }

    private async Task HandleIncomingConnection(WebSocket ws, ITransportContext context, CancellationToken token)
    {
        try
        {
            INewConnectionContext connectionCtx = context.CreateConnection();
            IChannel upChannel = connectionCtx.Upgrade();
            byte[] buffer = new byte[8192];

            while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var segment = new ArraySegment<byte>(buffer);
                WebSocketReceiveResult result = await ws.ReceiveAsync(segment, token);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Text || result.MessageType == WebSocketMessageType.Binary)
                {
                    ReadOnlySequence<byte> data = new ReadOnlySequence<byte>(buffer, 0, result.Count);
                    await upChannel.WriteAsync(data);
                }
            }

            await upChannel.CloseAsync();
            connectionCtx.Dispose();
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "WebRTC incoming connection handler error");
        }
    }

    public async Task DialAsync(ITransportContext context, Multiaddress remoteAddr, CancellationToken token)
    {
        _logger?.LogDebug("WebRTC dialing to {Address}", remoteAddr);

        Uri? signalingUri = GetSignalingUri(remoteAddr);
        if (signalingUri is null)
        {
            throw new Exception("WebRTC dial requires signaling server address (ws/wss)");
        }

        PeerId? peerId = remoteAddr.Get<PeerId>();
        ISignalingClient signaling = _signalingFactory.Create(signalingUri, peerId);

        await signaling.ConnectAsync(token);

        WebRtcPeerConnection peerConnection = new(_logger);

        SdpOffer offer = peerConnection.CreateOffer();
        await signaling.SendOfferAsync(offer, token);

        SdpAnswer? answer = await signaling.ReceiveAnswerAsync(token);
        if (answer is null)
        {
            throw new Exception("Failed to receive SDP answer from signaling server");
        }

        peerConnection.SetRemoteDescription(answer);

        foreach (IceCandidate candidate in await signaling.ReceiveIceCandidatesAsync(token))
        {
            peerConnection.AddIceCandidate(candidate);
        }

        await signaling.CloseAsync();

        WebSocket? dataChannel = peerConnection.CreateDataChannel();
        if (dataChannel is null)
        {
            throw new Exception("Failed to create WebRTC data channel");
        }

        INewConnectionContext connectionCtx = context.CreateConnection();
        connectionCtx.State.RemoteAddress = remoteAddr;

        IChannel upChannel = connectionCtx.Upgrade();
        _ = Task.Run(() => HandleOutgoingConnection(dataChannel, upChannel, connectionCtx, token));
    }

    private async Task HandleOutgoingConnection(WebSocket ws, IChannel upChannel, INewConnectionContext ctx, CancellationToken token)
    {
        try
        {
            await foreach (ReadOnlySequence<byte> data in upChannel.ReadAllAsync(token))
            {
                if (ws.State != WebSocketState.Open)
                    break;

                await ws.SendAsync(
                    data,
                    WebSocketMessageType.Binary,
                    true,
                    token);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "WebRTC outgoing connection error");
        }
        finally
        {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            ctx.Dispose();
        }
    }

    private static Uri? GetSignalingUri(Multiaddress addr)
    {
        if (addr.Has<WSS>())
        {
            string host = addr.ToString();
            return new Uri($"wss://{host}");
        }

        if (addr.Has<WS>())
        {
            string host = addr.ToString();
            return new Uri($"ws://{host}");
        }

        return null;
    }

    private static WebSocket CreateWebSocketServer(Uri uri)
    {
        ClientWebSocket client = new();
        client.ConnectAsync(uri, CancellationToken.None).Wait();
        return client;
    }
}

public class WebRtcPeerConnection
{
    private readonly ILogger<WebRtcProtocol>? _logger;
    private SdpOffer? _localOffer;
    private SdpAnswer? _remoteAnswer;
    private List<IceCandidate> _iceCandidates = [];

    public WebRtcPeerConnection(ILogger<WebRtcProtocol>? logger = null)
    {
        _logger = logger;
    }

    public SdpOffer CreateOffer()
    {
        _localOffer = new SdpOffer
        {
            Version = 0,
            Origin = "libp2p-webrtc 0 0 IN IP4 127.0.0.1",
            SessionName = "-",
            Timing = "0 0",
            Media = [
                new SdpMedia
                {
                    Type = "application",
                    Protocol = "UDP",
                    Port = 9,
                    Format = "sctp",
                    SdpMid = "0",
                    Setup = "actpass"
                }
            ]
        };
        return _localOffer;
    }

    public void SetRemoteDescription(SdpAnswer answer)
    {
        _remoteAnswer = answer;
    }

    public void AddIceCandidate(IceCandidate candidate)
    {
        _iceCandidates.Add(candidate);
    }

    public WebSocket? CreateDataChannel()
    {
        return null;
    }
}

public record SdpOffer
{
    public int Version { get; init; }
    public string Origin { get; init; } = "";
    public string SessionName { get; init; } = "-";
    public string Timing { get; init; } = "0 0";
    public List<SdpMedia> Media { get; init; } = [];
}

public record SdpAnswer
{
    public int Version { get; init; }
    public string Origin { get; init; } = "";
    public string SessionName { get; init; } = "-";
    public string Timing { get; init; } = "0 0";
    public List<SdpMedia> Media { get; init; } = [];
}

public record SdpMedia
{
    public string Type { get; init; } = "";
    public string Protocol { get; init; } = "";
    public int Port { get; init; }
    public string Format { get; init; } = "";
    public string? SdpMid { get; init; }
    public string? Setup { get; init; }
}

public record IceCandidate
{
    public string Foundation { get; init; } = "";
    public int ComponentId { get; init; }
    public string Transport { get; init; } = "UDP";
    public string Priority { get; init; } = "";
    public string Address { get; init; } = "";
    public int Port { get; init; }
    public string? Typ { get; init; }
    public string? Raddr { get; init; }
    public int? Rport { get; init; }
    public List<string> Extensions { get; init; } = [];

    public string ToIceFormat()
    {
        string baseStr = $"a=candidate:{Foundation} {ComponentId} {Transport} {Priority} {Address} {Port} typ {Typ ?? "host"}";
        if (Raddr is not null && Rport is not null)
        {
            baseStr += $" raddr {Raddr} rport {Rport}";
        }
        return baseStr;
    }

    public static IceCandidate Parse(string candidateLine)
    {
        string[] parts = candidateLine.Replace("a=candidate:", "").Split(' ');
        return new IceCandidate
        {
            Foundation = parts.Length > 0 ? parts[0] : "",
            ComponentId = parts.Length > 1 ? int.Parse(parts[1]) : 1,
            Transport = parts.Length > 2 ? parts[2] : "UDP",
            Priority = parts.Length > 3 ? parts[3] : "",
            Address = parts.Length > 4 ? parts[4] : "",
            Port = parts.Length > 5 ? int.Parse(parts[5]) : 0
        };
    }
}

public interface ISignalingClientFactory
{
    ISignalingClient Create(Uri signalingUri, PeerId? targetPeer);
}

public interface ISignalingClient
{
    Task ConnectAsync(CancellationToken token);
    Task SendOfferAsync(SdpOffer offer, CancellationToken token);
    Task<SdpAnswer?> ReceiveAnswerAsync(CancellationToken token);
    Task<List<IceCandidate>> ReceiveIceCandidatesAsync(CancellationToken token);
    Task CloseAsync();
}

public class SignalingClientFactory : ISignalingClientFactory
{
    private readonly ILoggerFactory? _loggerFactory;

    public SignalingClientFactory(ILoggerFactory? loggerFactory = null)
    {
        _loggerFactory = loggerFactory;
    }

    public ISignalingClient Create(Uri signalingUri, PeerId? targetPeer)
    {
        return new SignalingClient(signalingUri, targetPeer, _loggerFactory?.CreateLogger<SignalingClient>());
    }
}

public class SignalingClient : ISignalingClient
{
    private readonly Uri _signalingUri;
    private readonly PeerId? _targetPeer;
    private readonly ILogger<SignalingClient>? _logger;
    private ClientWebSocket? _ws;

    public SignalingClient(Uri signalingUri, PeerId? targetPeer, ILogger<SignalingClient>? logger = null)
    {
        _signalingUri = signalingUri;
        _targetPeer = targetPeer;
        _logger = logger;
    }

    public async Task ConnectAsync(CancellationToken token)
    {
        _ws = new ClientWebSocket();
        await _ws.ConnectAsync(_signalingUri, token);
        _logger?.LogDebug("Connected to signaling server {Uri}", _signalingUri);
    }

    public async Task SendOfferAsync(SdpOffer offer, CancellationToken token)
    {
        string sdp = SerializeSdpOffer(offer);
        byte[] data = Encoding.UTF8.GetBytes(sdp);
        await _ws!.SendAsync(new ReadOnlyMemory<byte>(data), WebSocketMessageType.Text, true, token);
    }

    public async Task<SdpAnswer?> ReceiveAnswerAsync(CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        WebSocketReceiveResult result = await _ws!.ReceiveAsync(buffer, token);

        if (result.MessageType == WebSocketMessageType.Text)
        {
            string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
            return ParseSdpAnswer(message);
        }

        return null;
    }

    public async Task<List<IceCandidate>> ReceiveIceCandidatesAsync(CancellationToken token)
    {
        List<IceCandidate> candidates = [];
        byte[] buffer = new byte[4096];

        while (_ws!.State == WebSocketState.Open)
        {
            WebSocketReceiveResult result = await _ws.ReceiveAsync(buffer, token);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (message.StartsWith("a=candidate:"))
                {
                    candidates.Add(IceCandidate.Parse(message));
                }
            }
            else if (result.MessageType == WebSocketMessageType.Close)
            {
                break;
            }
        }

        return candidates;
    }

    public async Task CloseAsync()
    {
        if (_ws?.State == WebSocketState.Open)
        {
            await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
        }
        _ws?.Dispose();
    }

    private static string SerializeSdpOffer(SdpOffer offer)
    {
        StringBuilder sb = new();
        sb.AppendLine($"v={offer.Version}");
        sb.AppendLine($"o={offer.Origin}");
        sb.AppendLine($"s={offer.SessionName}");
        sb.AppendLine($"t={offer.Timing}");

        foreach (SdpMedia media in offer.Media)
        {
            sb.AppendLine($"m={media.Type} {media.Port} {media.Protocol} {media.Format}");
            if (media.SdpMid is not null)
            sb.AppendLine($"a=sdpMid:{media.SdpMid}");
            if (media.Setup is not null)
            sb.AppendLine($"a={media.Setup}:actpass");
        }

        return sb.ToString();
    }

    private static SdpAnswer? ParseSdpAnswer(string sdp)
    {
        try
        {
            SdpAnswer answer = new();
            string[] lines = sdp.Split('\n');

            foreach (string line in lines)
            {
                if (line.StartsWith("v="))
                    int.TryParse(line[2..], out int v);
                else if (line.StartsWith("o="))
                    answer = answer with { Origin = line[2..] };
                else if (line.StartsWith("s="))
                    answer = answer with { SessionName = line[2..] };
                else if (line.StartsWith("t="))
                    answer = answer with { Timing = line[2..] };
            }

            return answer;
        }
        catch
        {
            return null;
        }
    }
}