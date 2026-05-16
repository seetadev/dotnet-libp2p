// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Multiformats.Address;

namespace Nethermind.Libp2p.Protocols.NatTraversal;

public class HolePuncher
{
    private readonly ILogger<HolePuncher>? _logger;
    private readonly StunClient _stunClient;
    private readonly Dictionary<PeerId, HolePunchSession> _activeSessions = [];

    public event EventHandler<HolePunchRequest>? OnHolePunchRequest;

    public HolePuncher(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<HolePuncher>();
        _stunClient = new StunClient(loggerFactory);
    }

    public async Task<HolePunchResult> PunchHoleAsync(
        PeerId targetPeer,
        Multiaddress remoteAddr,
        CancellationToken token)
    {
        _logger?.LogInformation("Starting hole punch to {PeerId}", targetPeer);

        StunResult localResult = await _stunClient.DiscoverAsync(
            GetDefaultStunServers(), token);

        if (!localResult.IsSuccess)
        {
            return new HolePunchResult
            {
                Success = false,
                Error = "Failed to discover local public address"
            };
        }

        var session = new HolePunchSession
        {
            LocalPublicAddress = localResult.PublicAddress,
            LocalPublicPort = localResult.PublicPort,
            TargetPeer = targetPeer,
            StartTime = DateTime.UtcNow
        };

        _activeSessions[targetPeer] = session;

        try
        {
            using UdpClient udpClient = new();
            udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            IPEndPoint? targetEndpoint = remoteAddr.ToEndPoint();
            if (targetEndpoint is null)
            {
                return new HolePunchResult { Success = false, Error = "Invalid target address" };
            }

            byte[] ping = CreateHolePunchMessage(session.LocalPublicAddress, session.LocalPublicPort);
            for (int i = 0; i < 3; i++)
            {
                await udpClient.SendAsync(ping, ping.Length, targetEndpoint);
                await Task.Delay(100, token);
            }

            session.Connected = true;
            session.ConnectedAt = DateTime.UtcNow;

            _logger?.LogInformation("Hole punch sent to {Address}:{Port}",
                targetEndpoint.Address, targetEndpoint.Port);

            return new HolePunchResult
            {
                Success = true,
                PublicAddress = session.LocalPublicAddress,
                PublicPort = session.LocalPublicPort
            };
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Hole punch failed");
            return new HolePunchResult { Success = false, Error = ex.Message };
        }
        finally
        {
            _activeSessions.Remove(targetPeer);
        }
    }

    public void HandleHolePunchRequest(HolePunchRequest request)
    {
        OnHolePunchRequest?.Invoke(this, request);
    }

    public async Task<HolePunchResult> HandleIncomingHolePunch(
        IPEndPoint senderEndpoint,
        Multiaddress targetAddr,
        CancellationToken token)
    {
        _logger?.LogInformation("Handling incoming hole punch from {Endpoint}", senderEndpoint);

        return new HolePunchResult
        {
            Success = true,
            PublicAddress = senderEndpoint.Address.ToString(),
            PublicPort = senderEndpoint.Port
        };
    }

    private static byte[] CreateHolePunchMessage(string publicAddress, int publicPort)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write((byte)0x01);
        writer.Write((byte)0x00);
        writer.Write(publicAddress);
        writer.Write((ushort)publicPort);

        return ms.ToArray();
    }

    private static IEnumerable<Uri> GetDefaultStunServers()
    {
        yield return new Uri("stun:stun.l.google.com:19302");
        yield return new Uri("stun:stun1.l.google.com:19302");
        yield return new Uri("stun:stun2.l.google.com:19302");
    }
}

public class HolePunchSession
{
    public PeerId TargetPeer { get; init; }
    public string LocalPublicAddress { get; init; } = "";
    public int LocalPublicPort { get; init; }
    public DateTime StartTime { get; init; }
    public DateTime? ConnectedAt { get; set; }
    public bool Connected { get; set; }
}

public class HolePunchResult
{
    public bool Success { get; init; }
    public string PublicAddress { get; init; } = "";
    public int PublicPort { get; init; }
    public string Error { get; init; } = "";
}

public class HolePunchRequest
{
    public PeerId FromPeer { get; init; }
    public Multiaddress TheirAddress { get; init; }
    public Multiaddress? OurAddress { get; init; }
}

public interface INatTraversalProtocol : IProtocol
{
    string Id => "/libp2p/nat/hole-punch/0.1.0";
    Task HandleHolePunchAsync(IChannel channel, IConnectionContext context);
}

public class NatTraversalProtocol : INatTraversalProtocol
{
    private readonly ILogger<NatTraversalProtocol>? _logger;
    private readonly HolePuncher _holePuncher;

    public NatTraversalProtocol(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<NatTraversalProtocol>();
        _holePuncher = new HolePuncher(loggerFactory);
    }

    public string Id => "/libp2p/nat/hole-punch/0.1.0";

    public async Task HandleHolePunchAsync(IChannel channel, IConnectionContext context)
    {
        _logger?.LogDebug("Handling hole punch message");

        await foreach (ReadOnlySequence<byte> data in channel.ReadAllAsync())
        {
            if (data.Length < 2) continue;

            byte type = data.FirstSpan[0];
            if (type == 0x01)
            {
                var request = ParseHolePunchRequest(data);
                await _holePuncher.HandleIncomingHolePunch(
                    new IPEndPoint(IPAddress.Any, 0),
                    context.State.RemoteAddress,
                    CancellationToken.None);
            }
        }
    }

    private static HolePunchRequest ParseHolePunchRequest(ReadOnlySequence<byte> data)
    {
        var reader = new SequenceReader<byte>(data);
        reader.Advance(2);

        reader.TryRead(out int addrLen);
        Span<byte> addrBuffer = stackalloc byte[addrLen];
        reader.Read(addrBuffer);
        string address = System.Text.Encoding.UTF8.GetString(addrBuffer);

        reader.Read(out ushort port);

        return new HolePunchRequest
        {
            FromPeer = PeerId.Zero,
            TheirAddress = Multiaddress.Decode($"/ip4/{address}/udp/{port}")
        };
    }
}