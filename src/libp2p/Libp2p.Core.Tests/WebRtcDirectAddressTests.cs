// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using Multiformats.Address;
using Nethermind.Libp2p.Core.Utils;

namespace Nethermind.Libp2p.Core.Tests;

public class WebRtcDirectAddressTests
{
    private const string Certhash = "uEiAw_J9GnCB0Gd_dCqtfJ6hslzyU5AVI25N1zKLpFZc7mQ";
    private const string PeerId = "12D3KooWD3eckifWpRn9wQpMG9R9hX3sD158z7EqHWmweQAJU5SA";

    [Test]
    public void TryParse_ParsesWebRtcDirectAddressWithPeerId()
    {
        Multiaddress multiaddress = $"/ip4/127.0.0.1/udp/9090/webrtc-direct/certhash/{Certhash}/p2p/{PeerId}";

        bool parsed = WebRtcDirectAddress.TryParse(multiaddress, out WebRtcDirectAddress? address);

        Assert.That(parsed, Is.True);
        Assert.That(address, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(address!.IpProtocol, Is.EqualTo("ip4"));
            Assert.That(address.Host, Is.EqualTo("127.0.0.1"));
            Assert.That(address.UdpPort, Is.EqualTo(9090));
            Assert.That(address.Certhash, Is.EqualTo(Certhash));
            Assert.That(address.PeerId, Is.EqualTo(PeerId));
        });
    }

    [Test]
    public void TryParse_ParsesWebRtcDirectAddressWithoutPeerId()
    {
        Multiaddress multiaddress = $"/ip4/127.0.0.1/udp/9090/webrtc-direct/certhash/{Certhash}";

        bool parsed = WebRtcDirectAddress.TryParse(multiaddress, out WebRtcDirectAddress? address);

        Assert.That(parsed, Is.True);
        Assert.That(address, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(address!.UdpPort, Is.EqualTo(9090));
            Assert.That(address.Certhash, Is.EqualTo(Certhash));
            Assert.That(address.PeerId, Is.Null);
        });
    }

    [TestCase("/ip4/127.0.0.1/tcp/9090/webrtc-direct/certhash/" + Certhash)]
    [TestCase("/ip4/127.0.0.1/udp/9090/webrtc/p2p/" + PeerId)]
    [TestCase("/ip4/127.0.0.1/udp/9090/webrtc-direct")]
    [TestCase("/dns4/example.com/udp/9090/webrtc-direct/certhash/" + Certhash)]
    public void TryParse_RejectsNonWebRtcDirectAddresses(string value)
    {
        Multiaddress multiaddress = value;

        bool parsed = WebRtcDirectAddress.TryParse(multiaddress, out WebRtcDirectAddress? address);

        Assert.That(parsed, Is.False);
        Assert.That(address, Is.Null);
    }

    [Test]
    public void IsWebRtcDirect_ReturnsTrueForMatchingAddress()
    {
        Multiaddress multiaddress = $"/ip4/127.0.0.1/udp/9090/webrtc-direct/certhash/{Certhash}";

        Assert.That(WebRtcDirectAddress.IsWebRtcDirect(multiaddress), Is.True);
    }
}
