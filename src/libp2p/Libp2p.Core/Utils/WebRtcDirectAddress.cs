// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Globalization;
using Multiformats.Address;

namespace Nethermind.Libp2p.Core.Utils;

/// <summary>
/// Parsed representation of a libp2p WebRTC Direct multiaddr.
/// </summary>
public sealed record WebRtcDirectAddress(
    string IpProtocol,
    string Host,
    int UdpPort,
    string Certhash,
    string? PeerId)
{
    private const string Ip4 = "ip4";
    private const string Ip6 = "ip6";
    private const string Udp = "udp";
    private const string WebRtcDirect = "webrtc-direct";
    private const string CerthashProtocol = "certhash";
    private const string P2p = "p2p";

    /// <summary>
    /// Parses addresses of the form
    /// /ip4|ip6/{host}/udp/{port}/webrtc-direct/certhash/{hash}[/p2p/{peer-id}].
    /// </summary>
    public static bool TryParse(Multiaddress multiaddress, out WebRtcDirectAddress? address)
    {
        ArgumentNullException.ThrowIfNull(multiaddress);

        address = null;
        string[] parts = multiaddress.ToString().Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length is not 7 and not 9)
        {
            return false;
        }

        if (parts[0] is not Ip4 and not Ip6)
        {
            return false;
        }

        if (parts[2] != Udp || parts[4] != WebRtcDirect || parts[5] != CerthashProtocol)
        {
            return false;
        }

        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port < 0
            || port > ushort.MaxValue)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parts[1]) || string.IsNullOrWhiteSpace(parts[6]))
        {
            return false;
        }

        string? peerId = null;
        if (parts.Length == 9)
        {
            if (parts[7] != P2p || string.IsNullOrWhiteSpace(parts[8]))
            {
                return false;
            }

            peerId = parts[8];
        }

        address = new WebRtcDirectAddress(parts[0], parts[1], port, parts[6], peerId);
        return true;
    }

    public static bool IsWebRtcDirect(Multiaddress multiaddress)
    {
        return TryParse(multiaddress, out _);
    }
}
