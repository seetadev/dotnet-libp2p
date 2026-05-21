// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Relay.Dto;
using System.Buffers;
using System.Collections.Concurrent;

namespace Nethermind.Libp2p.Protocols;

/// <summary>
/// Circuit Relay v2 Stop protocol: governs connection termination between the relay and the target peer.
/// Spec: <see href="https://github.com/libp2p/specs/blob/master/relay/circuit-v2.md">circuit-v2</see>.
/// </summary>
public class RelayStopProtocol : ISessionProtocol<StopMessage, StopMessage>
{
    private static readonly MessageParser<StopMessage> Parser = StopMessage.Parser;
    private readonly ILogger<RelayStopProtocol>? _logger;
    private readonly ConcurrentDictionary<(string SessionId, PeerId Initiator), BridgeState> _pendingBridges = new();

    public RelayStopProtocol(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<RelayStopProtocol>();
    }

    public string Id => "/libp2p/circuit/relay/0.2.0/stop";

    /// <summary>
    /// Called on the target peer when the relay dials the Stop protocol.
    /// After the CONNECT handshake, the channel is kept alive as a relayed data stream.
    /// </summary>
    public async Task ListenAsync(IChannel channel, ISessionContext context)
    {
        StopMessage request = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        if (request.Type != StopMessage.Types.Type.Connect)
        {
            _logger?.LogWarning("Stop Listen: unexpected type {Type}", request.Type);
            await SendStatusAsync(channel, Status.UnexpectedMessage).ConfigureAwait(false);
            return;
        }

        _logger?.LogDebug("Stop Listen: CONNECT from initiator {PeerId}", request.Peer?.Id != null ? Convert.ToHexString(request.Peer.Id.ToByteArray()) : "?");
        await SendStatusAsync(channel, Status.Ok).ConfigureAwait(false);
        _logger?.LogDebug("Stop Listen: STATUS OK sent, stream is now relayed connection");

        // Keep channel alive for relayed data — reads until the remote side closes.
        try
        {
            await foreach (ReadOnlySequence<byte> _ in channel.ReadAllAsync().ConfigureAwait(false))
            {
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Stop Listen: relayed connection read terminated");
        }

        _logger?.LogDebug("Stop Listen: relayed connection closed");
    }

    /// <summary>
    /// Called on the relay when dialing the Stop protocol to the target.
    /// </summary>
    public async Task<StopMessage> DialAsync(IChannel channel, ISessionContext context, StopMessage request)
    {
        if (request.Type != StopMessage.Types.Type.Connect)
        {
            throw new ArgumentException("StopMessage must be CONNECT when dialing.", nameof(request));
        }

        _logger?.LogDebug("Stop Dial: sending CONNECT");
        await channel.WriteSizeAndProtobufAsync(request).ConfigureAwait(false);
        StopMessage response = await channel.ReadPrefixedProtobufAsync(Parser).ConfigureAwait(false);
        _logger?.LogDebug("Stop Dial: received STATUS {Status}", response.Status);

        if (response.Status == Status.Ok && request.Peer?.Id is not null && !request.Peer.Id.IsEmpty)
        {
            PeerId initiatorPeerId = new(request.Peer.Id.ToByteArray());
            var key = (context.Id, initiatorPeerId);

            if (_pendingBridges.TryGetValue(key, out BridgeState? bridgeState))
            {
                _logger?.LogDebug("Stop Dial: storing stop channel for relay bridge (initiator {Initiator}, session {SessionId})", initiatorPeerId, context.Id);
                bridgeState.StopChannel = channel;
                bridgeState.StopChannelReady.TrySetResult();
            }
            else
            {
                _logger?.LogDebug("Stop Dial: no pending bridge found for initiator {Initiator} and session {SessionId}", initiatorPeerId, context.Id);
            }
        }

        return response;
    }

    private static async Task SendStatusAsync(IChannel channel, Status status)
    {
        var msg = new StopMessage
        {
            Type = StopMessage.Types.Type.Status,
            Status = status
        };
        await channel.WriteSizeAndProtobufAsync(msg).ConfigureAwait(false);
    }

    internal void RegisterPendingBridge(ISessionContext sessionContext, PeerId initiatorPeerId, IChannel hopChannel)
    {
        var key = (sessionContext.Id, initiatorPeerId);
        _pendingBridges[key] = new BridgeState(hopChannel);
    }

    /// <summary>
    /// Awaits the stop channel to be available and then bridges the hop and stop channels,
    /// keeping the protocol task alive so the framework does not close the underlying streams.
    /// </summary>
    internal async Task AwaitAndBridgeAsync(ISessionContext sessionContext, PeerId initiatorPeerId)
    {
        var key = (sessionContext.Id, initiatorPeerId);
        if (!_pendingBridges.TryRemove(key, out BridgeState? bridgeState))
        {
            _logger?.LogDebug("Relay bridge: no state found for {Initiator} / {SessionId}", initiatorPeerId, sessionContext.Id);
            return;
        }

        await bridgeState.StopChannelReady.Task.ConfigureAwait(false);
        _logger?.LogDebug("Relay bridge: starting bidirectional relay between initiator {Initiator} and session {SessionId}", initiatorPeerId, sessionContext.Id);

        await BridgeAsync(bridgeState.HopChannel, bridgeState.StopChannel).ConfigureAwait(false);
    }

    private static Task BridgeAsync(IChannel hopChannel, IChannel stopChannel)
    {
        return Task.Run(async () =>
        {
            Task pumpHopToStop = PumpAsync(hopChannel, stopChannel);
            Task pumpStopToHop = PumpAsync(stopChannel, hopChannel);

            await Task.WhenAny(pumpHopToStop, pumpStopToHop).ConfigureAwait(false);

            await hopChannel.CloseAsync().ConfigureAwait(false);
            await stopChannel.CloseAsync().ConfigureAwait(false);
        });
    }

    private static async Task PumpAsync(IChannel from, IChannel to)
    {
        try
        {
            await foreach (ReadOnlySequence<byte> data in from.ReadAllAsync())
            {
                IOResult result = await to.WriteAsync(data).ConfigureAwait(false);
                if (result != IOResult.Ok)
                {
                    break;
                }
            }
        }
        catch
        {
            // Channel closed — bridge terminates
        }
    }

    private class BridgeState
    {
        public IChannel HopChannel { get; }
        public IChannel? StopChannel { get; set; }
        public TaskCompletionSource StopChannelReady { get; } = new();

        public BridgeState(IChannel hopChannel)
        {
            HopChannel = hopChannel;
        }
    }
}
