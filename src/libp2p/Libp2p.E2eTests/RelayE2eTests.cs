// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Google.Protobuf;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Multiformats.Address;
using Nethermind.Libp2p;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Discovery;
using Nethermind.Libp2p.Core.TestsBase;
using Nethermind.Libp2p.Protocols;
using Nethermind.Libp2p.Protocols.Relay;
using Nethermind.Libp2p.Protocols.Relay.Dto;
using NSubstitute;
using NUnit.Framework;
using System.Buffers;
using System.Text;

namespace Libp2p.E2eTests;

/// <summary>
/// Circuit relay v2 E2e tests. These run in Libp2p.E2eTests (not Pubsub E2eTests);
/// any failure in Libp2p.Protocols.Pubsub.E2eTests is unrelated (e.g. flaky reconnection tests).
/// </summary>
public class RelayE2eTestSetup : E2eTestSetup
{
    protected override IPeerFactoryBuilder ConfigureLibp2p(ILibp2pPeerFactoryBuilder builder)
    {
        // Reuse the base stack (Identify, RequestResponse sample, etc.) and enable relay support.
        return base.ConfigureLibp2p(builder.WithRelay());
    }
}

[TestFixture]
public class RelayE2eTests
{
    [Test]
    public async Task CircuitRelay_ReserveAndConnect_Succeeds()
    {
        const int relayIndex = 0;
        const int initiatorIndex = 1;
        const int targetIndex = 2;

        await using RelayE2eTestSetup test = new();

        await test.AddPeersAsync(3);

        ILocalPeer relay = test.Peers[relayIndex];
        ILocalPeer initiator = test.Peers[initiatorIndex];
        ILocalPeer target = test.Peers[targetIndex];

        // Use first listen address of the relay for simplicity (all are localhost in tests).
        Multiaddress relayAddr = relay.ListenAddresses.First();

        // 1. Target reserves a slot at the relay (Hop RESERVE).
        ISession targetToRelaySession = await target.DialAsync(relayAddr);

        HopMessage reserveRequest = new()
        {
            Type = HopMessage.Types.Type.Reserve
        };

        HopMessage reserveResponse =
            await targetToRelaySession.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(reserveRequest);

        Assert.That(reserveResponse.Status, Is.EqualTo(Status.Ok), "RESERVE should succeed");
        Assert.That(reserveResponse.Reservation, Is.Not.Null, "Reservation details should be present");
        Assert.That(reserveResponse.Reservation.Addrs.Count, Is.GreaterThan(0), "Relay should report at least one listen address");

        // Sanity-check that the reservation is visible in the relay's reservation store.
        IRelayReservationStore reservationStore =
            (IRelayReservationStore)test.ServiceProviders[relayIndex].GetService(typeof(IRelayReservationStore))!;

        ReservationEntry? entry = reservationStore.TryGet(target.Identity.PeerId);
        Assert.That(entry, Is.Not.Null, "Reservation entry should exist for target peer");

        // 2. Initiator asks the relay to CONNECT to the reserved target (Hop CONNECT).
        ISession initiatorToRelaySession = await initiator.DialAsync(relayAddr);

        HopMessage connectRequest = new()
        {
            Type = HopMessage.Types.Type.Connect,
            Peer = new Peer
            {
                Id = ByteString.CopyFrom(target.Identity.PeerId.Bytes)
            }
        };

        HopMessage connectResponse =
            await initiatorToRelaySession.DialAsync<RelayHopProtocol, HopMessage, HopMessage>(connectRequest);

        Assert.That(connectResponse.Status, Is.EqualTo(Status.Ok), "CONNECT should succeed once reservation exists");
    }

    [Test]
    public async Task Test_RelayBridge_DataForwarding_Direct()
    {
        // This test validates that the relay bridge correctly forwards data between
        // the hop channel (initiator→relay) and stop channel (relay→target).
        // Uses TestChannel directly to avoid the full E2E TCP/Noise/Yamux stack.

        // Channel pairs
        var initiatorToRelay = new TestChannel();
        var relayToInitiator = initiatorToRelay.Reverse();
        var relayToTarget = new TestChannel();
        var targetToRelay = relayToTarget.Reverse();

        PeerId initiatorPeerId = TestPeers.PeerId(1);
        PeerId targetPeerId = TestPeers.PeerId(2);

        // Real protocol instances
        var store = new RelayReservationStore();
        var stopProtocol = new RelayStopProtocol();
        var hopProtocol = new RelayHopProtocol(store, stopProtocol);

        // Mock target session context
        ISessionContext targetSessionContext = Substitute.For<ISessionContext>();
        targetSessionContext.Id.Returns("target-session-1");

        // When the relay dials the Stop protocol on the target's session,
        // route it through our test channel pair
        targetSessionContext
            .DialAsync<RelayStopProtocol, StopMessage, StopMessage>(
                Arg.Any<StopMessage>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                StopMessage request = callInfo.Arg<StopMessage>();
                return await stopProtocol.DialAsync(relayToTarget, targetSessionContext, request);
            });

        // 1. Register reservation for target
        store.Add(targetPeerId,
            (ulong)DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds(),
            [], null, targetSessionContext);

        // 2. Run Stop protocol listener on the target side
        Task stopListenTask = stopProtocol.ListenAsync(targetToRelay, targetSessionContext);

        // 3. Simulate Hop CONNECT: this is what HandleConnectAsync does internally
        stopProtocol.RegisterPendingBridge(targetSessionContext, initiatorPeerId, relayToInitiator);

        HopMessage connectRequest = new()
        {
            Type = HopMessage.Types.Type.Connect,
            Peer = new Peer { Id = ByteString.CopyFrom(targetPeerId.Bytes) }
        };

        // 4. Dial Hop protocol from initiator (this triggers the relay's CONNECT handling)
        Task<HopMessage> hopDialTask = hopProtocol.DialAsync(initiatorToRelay,
            CreatePeerContext(TestPeers.Identity(1), TestPeers.Multiaddr(1), targetPeerId.ToString()),
            connectRequest);

        // 5. Listen on relay for Hop CONNECT
        Task hopListenTask = hopProtocol.ListenAsync(relayToInitiator,
            CreatePeerContext(TestPeers.Identity(2), TestPeers.Multiaddr(2), initiatorPeerId.ToString()));

        HopMessage hopResponse = await hopDialTask;
        Assert.That(hopResponse.Status, Is.EqualTo(Status.Ok), "Hop CONNECT should succeed");

        // 6. Let the bridge start — AwaitAndBridgeAsync is called inside HandleConnectAsync
        //    which is triggered by the ListenAsync above. Give it a moment.
        await Task.Delay(500);

        // 7. Send data from initiator through the relay bridge
        byte[] sentData = [0x01, 0x02, 0x03, 0x04, 0x05];
        await initiatorToRelay.WriteAsync(new ReadOnlySequence<byte>(sentData));

        // 8. Read data on the target side (forwarded by the bridge)
        byte[] receivedBytes = new byte[5];
        ReadOnlySequence<byte> received = await targetToRelay.ReadAsync(5, CancellationToken.None);
        received.CopyTo(receivedBytes);

        Assert.That(receivedBytes, Is.EqualTo(sentData),
            "Data should be forwarded unchanged through the relay bridge");

        // 9. Clean up
        await initiatorToRelay.CloseAsync();
        await targetToRelay.CloseAsync();
        await stopListenTask;
        await hopListenTask;
    }

    private static IConnectionContext CreatePeerContext(Identity identity, Multiaddress listenAddr, string remotePeerId)
    {
        IConnectionContext ctx = Substitute.For<IConnectionContext>();
        ctx.Peer.Identity.Returns(identity);
        ctx.Peer.ListenAddresses.Returns([listenAddr]);
        ctx.State.Returns(new State
        {
            RemoteAddress = $"/ip4/0.0.0.0/tcp/0/p2p/{remotePeerId}"
        });
        return ctx;
    }
}

