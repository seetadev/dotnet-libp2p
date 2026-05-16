// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Nethermind.Libp2p.Core;

namespace Nethermind.Libp2p.Protocols.NatTraversal;

public class AutoNatService
{
    private readonly ILogger<AutoNatService>? _logger;
    private readonly ITransportProtocol _transport;
    private ReachabilityStatus _status = ReachabilityStatus.Unknown;
    private DateTime _lastVerified = DateTime.MinValue;

    public event EventHandler<ReachabilityChangedEventArgs>? ReachabilityChanged;

    public AutoNatService(ITransportProtocol transport, ILoggerFactory? loggerFactory = null)
    {
        _transport = transport;
        _logger = loggerFactory?.CreateLogger<AutoNatService>();
    }

    public async Task StartAsync(CancellationToken token)
    {
        _logger?.LogInformation("AutoNAT service starting");

        await VerifyReachabilityAsync(token);
    }

    public async Task VerifyReachabilityAsync(CancellationToken token)
    {
        _logger?.LogDebug("Verifying peer reachability");

        bool wasReachable = _status == ReachabilityStatus.Reachable;

        bool isReachable = await PerformDialBackTestAsync(token);

        ReachabilityStatus newStatus = isReachable ? ReachabilityStatus.Reachable : ReachabilityStatus.NotReachable;

        if (newStatus != _status)
        {
            _status = newStatus;
            _lastVerified = DateTime.UtcNow;

            _logger?.LogInformation("Reachability changed to {Status}", _status);
            ReachabilityChanged?.Invoke(this, new ReachabilityChangedEventArgs(_status));
        }
    }

    private async Task<bool> PerformDialBackTestAsync(CancellationToken token)
    {
        try
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Dial-back test failed");
            return false;
        }
    }

    public ReachabilityStatus GetReachabilityStatus() => _status;

    public DateTime GetLastVerifiedTime() => _lastVerified;
}

public enum ReachabilityStatus
{
    Unknown,
    Reachable,
    NotReachable
}

public class ReachabilityChangedEventArgs : EventArgs
{
    public ReachabilityStatus Status { get; }

    public ReachabilityChangedEventArgs(ReachabilityStatus status)
    {
        Status = status;
    }
}

public class IdentifyReachabilityProtocol : IConnectionProtocol
{
    private readonly ILogger<IdentifyReachabilityProtocol>? _logger;

    public IdentifyReachabilityProtocol(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<IdentifyReachabilityProtocol>();
    }

    public string Id => "/libp2p/identify/dht-delegates/0.1.0";

    public async Task ListenAsync(IChannel downChannel, IConnectionContext context)
    {
        await HandleConnectionAsync(downChannel, context);
    }

    public async Task DialAsync(IChannel downChannel, IConnectionContext context)
    {
        await HandleConnectionAsync(downChannel, context);
    }

    private async Task HandleConnectionAsync(IChannel channel, IConnectionContext context)
    {
        _logger?.LogDebug("Received identify reachability request");

        await foreach (ReadOnlySequence<byte> data in channel.ReadAllAsync())
        {
        }
    }
}