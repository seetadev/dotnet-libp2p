// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Multiformats.Address;
using Multiformats.Address.Protocols;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Core.Enums;
using Nethermind.Libp2p.Protocols;

namespace Nethermind.Libp2p.Protocols.Tests;

public class WebRtcProtocolTests
{
    private readonly WebRtcProtocol _protocol;

    public WebRtcProtocolTests()
    {
        _protocol = new WebRtcProtocol();
    }

    [Test]
    public void ProtocolId_IsCorrect()
    {
        Assert.That(_protocol.Id, Is.EqualTo("webrtc"));
    }

    [Test]
    public void IsAddressMatch_WithWebrtcAddress_ReturnsTrue()
    {
        Multiaddress addr = Multiaddress.Decode("/ip4/127.0.0.1/tcp/443/wss/p2p/QmTestPeer/webrtc");
        Assert.That(WebRtcProtocol.IsAddressMatch(addr), Is.True);
    }

    [Test]
    public void IsAddressMatch_WithWebrtcDirectAddress_ReturnsTrue()
    {
        Multiaddress addr = Multiaddress.Decode("/ip4/127.0.0.1/tcp/443/wss/p2p/QmTestPeer/webrtc-direct");
        Assert.That(WebRtcProtocol.IsAddressMatch(addr), Is.True);
    }

    [Test]
    public void IsAddressMatch_WithTcpAddress_ReturnsFalse()
    {
        Multiaddress addr = Multiaddress.Decode("/ip4/127.0.0.1/tcp/8080/p2p/QmTestPeer");
        Assert.That(WebRtcProtocol.IsAddressMatch(addr), Is.False);
    }

    [Test]
    public void IsAddressMatch_WithQuicAddress_ReturnsFalse()
    {
        Multiaddress addr = Multiaddress.Decode("/ip4/127.0.0.1/udp/443/quic-v1/p2p/QmTestPeer");
        Assert.That(WebRtcProtocol.IsAddressMatch(addr), Is.False);
    }

    [Test]
    public void GetDefaultAddresses_ReturnsEmptyArray()
    {
        PeerId peerId = PeerId.Generate();
        Multiaddress[] addresses = WebRtcProtocol.GetDefaultAddresses(peerId);
        Assert.That(addresses, Is.Empty);
    }
}

public class IceCandidateTests
{
    [Test]
    public void Parse_CandidateLine_ReturnsIceCandidate()
    {
        string line = "a=candidate:842163049 1 UDP 1677729535 192.168.1.100 5000 typ host";
        IceCandidate candidate = IceCandidate.Parse(line);

        Assert.That(candidate.Foundation, Is.EqualTo("842163049"));
        Assert.That(candidate.ComponentId, Is.EqualTo(1));
        Assert.That(candidate.Transport, Is.EqualTo("UDP"));
        Assert.That(candidate.Priority, Is.EqualTo("1677729535"));
        Assert.That(candidate.Address, Is.EqualTo("192.168.1.100"));
        Assert.That(candidate.Port, Is.EqualTo(5000));
    }

    [Test]
    public void ToIceFormat_ValidCandidate_ReturnsFormattedString()
    {
        IceCandidate candidate = new()
        {
            Foundation = "842163049",
            ComponentId = 1,
            Transport = "UDP",
            Priority = "1677729535",
            Address = "192.168.1.100",
            Port = 5000,
            Typ = "host"
        };

        string formatted = candidate.ToIceFormat();

        Assert.That(formatted, Does.Contain("candidate:842163049"));
        Assert.That(formatted, Does.Contain("typ host"));
    }

    [Test]
    public void ToIceFormat_WithRelayCandidate_ReturnsRelayType()
    {
        IceCandidate candidate = new()
        {
            Foundation = "1",
            ComponentId = 1,
            Transport = "UDP",
            Priority = "1677729535",
            Address = "203.0.113.1",
            Port = 5000,
            Typ = "relay",
            Raddr = "192.168.1.100",
            Rport = 4000
        };

        string formatted = candidate.ToIceFormat();

        Assert.That(formatted, Does.Contain("typ relay"));
        Assert.That(formatted, Does.Contain("raddr 192.168.1.100"));
        Assert.That(formatted, Does.Contain("rport 4000"));
    }
}

public class SdpOfferTests
{
    [Test]
    public void CreateOffer_ReturnsValidOffer()
    {
        WebRtcPeerConnection peer = new();
        SdpOffer offer = peer.CreateOffer();

        Assert.That(offer.Version, Is.EqualTo(0));
        Assert.That(offer.Origin, Is.Not.Empty);
        Assert.That(offer.SessionName, Is.EqualTo("-"));
        Assert.That(offer.Media, Is.Not.Empty);
    }

    [Test]
    public void CreateOffer_MediaContainsSctp()
    {
        WebRtcPeerConnection peer = new();
        SdpOffer offer = peer.CreateOffer();

        Assert.That(offer.Media.First().Type, Is.EqualTo("application"));
        Assert.That(offer.Media.First().Format, Is.EqualTo("sctp"));
    }
}