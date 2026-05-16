// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Nethermind.Libp2p.Protocols.NatTraversal;

public class StunClient
{
    private readonly ILogger<StunClient>? _logger;
    private static readonly Dictionary<string, ushort> StunAttributes = new()
    {
        { "MAPPED-ADDRESS", 0x0001 },
        { "XOR-MAPPED-ADDRESS", 0x0020 },
        { "CHANGE-REQUEST", 0x0003 },
        { "SOURCE-ADDRESS", 0x0004 },
        { "RESPONSE-ADDRESS", 0x000b },
        { "PASSWORD", 0x0009 },
        { "MESSAGE-INTEGRITY", 0x0008 },
        { "ERROR-CODE", 0x000e },
        { "REALM", 0x0014 },
        { "NONCE", 0x0015 },
        { "XOR-RELAYED-ADDRESS", 0x001a },
        { "REQUESTED-TRANSPORT", 0x0019 },
        { "SOFTWARE", 0x8022 },
        { "FINGERPRINT", 0x8028 },
        { "TIMERS", 0x8025 }
    };

    public StunClient(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<StunClient>();
    }

    public async Task<StunResult> DiscoverAsync(IEnumerable<Uri> stunServers, CancellationToken token)
    {
        foreach (Uri server in stunServers)
        {
            try
            {
                StunResult result = await DiscoverSingleServerAsync(server, token);
                if (result.IsSuccess)
                {
                    _logger?.LogDebug("STUN discovery successful: {PublicAddress}:{Port}",
                        result.PublicAddress, result.PublicPort);
                    return result;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "STUN server {Server} failed", server);
            }
        }

        return new StunResult
        {
            IsSuccess = false,
            Error = "All STUN servers failed"
        };
    }

    private async Task<StunResult> DiscoverSingleServerAsync(Uri server, CancellationToken token)
    {
        using UdpClient client = new();
        client.Client.ReceiveTimeout = 3000;
        client.Client.SendTimeout = 3000;

        byte[] request = CreateBindingRequest();
        await client.SendAsync(request, request.Length, server.Host, server.Port);

        EndPoint? responseEP = new IPEndPoint(IPAddress.Any, 0);
        byte[] response = new byte[1024];
        int received = await client.ReceiveAsync(response, token);

        return ParseBindingResponse(response, received);
    }

    private static byte[] CreateBindingRequest()
    {
        byte[] transactionId = new byte[12];
        Random.Shared.NextBytes(transactionId);

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write((ushort)0x0001);
        writer.Write((ushort)0x0000);
        writer.Write((uint)0x2112A442);
        writer.Write(transactionId);

        return ms.ToArray();
    }

    private static StunResult ParseBindingResponse(byte[] data, int length)
    {
        if (length < 20)
            return new StunResult { IsSuccess = false, Error = "Response too short" };

        ushort messageType = (ushort)((data[0] << 8) | data[1]);
        if (messageType != 0x0101)
            return new StunResult { IsSuccess = false, Error = "Invalid response type" };

        using var ms = new MemoryStream(data, 20, length - 20);
        using var reader = new BinaryReader(ms);

        while (ms.Position < ms.Length - 4)
        {
            ushort attrType = reader.ReadUInt16();
            ushort attrLen = reader.ReadUInt16();

            if (attrType == 0x0020)
            {
                reader.ReadByte();
                byte port = reader.ReadByte();
                byte[] addr = reader.ReadBytes(4);

                return new StunResult
                {
                    IsSuccess = true,
                    PublicAddress = new IPAddress(addr).ToString(),
                    PublicPort = (port << 8) | (port >> 8),
                    NatType = DetectNatType(data, length)
                };
            }
            else
            {
                reader.ReadBytes(attrLen);
                if (attrLen % 4 > 0)
                    reader.ReadBytes(4 - (attrLen % 4));
            }
        }

        return new StunResult { IsSuccess = false, Error = "No mapped address found" };
    }

    private static NatType DetectNatType(byte[] data, int length)
    {
        return NatType.Unknown;
    }

    public bool IsStunServerReachable(Uri server, int timeoutMs = 3000)
    {
        try
        {
            using UdpClient client = new();
            client.Client.ReceiveTimeout = timeoutMs;
            client.Client.SendTimeout = timeoutMs;

            byte[] request = CreateBindingRequest();
            IAsyncResult ar = client.BeginSend(request, request.Length, server.Host, server.Port, null, null);

            if (ar.AsyncWaitHandle.WaitOne(timeoutMs))
            {
                return true;
            }
        }
        catch
        {
        }
        return false;
    }
}

public class StunResult
{
    public bool IsSuccess { get; init; }
    public string PublicAddress { get; init; } = "";
    public int PublicPort { get; init; }
    public NatType NatType { get; init; }
    public string Error { get; init; } = "";
}

public enum NatType
{
    Unknown,
    Open,
    FullCone,
    RestrictedCone,
    PortRestrictedCone,
    Symmetric
}

public class TurnClient
{
    private readonly ILogger<TurnClient>? _logger;
    private readonly string _username;
    private readonly string _password;
    private UdpClient? _client;
    private IPEndPoint? _relayEndpoint;

    public TurnClient(string username, string password, ILoggerFactory? loggerFactory = null)
    {
        _username = username;
        _password = password;
        _logger = loggerFactory?.CreateLogger<TurnClient>();
    }

    public async Task<TurnResult> AllocateAsync(Uri turnServer, CancellationToken token)
    {
        try
        {
            _client = new UdpClient();
            byte[] request = CreateAllocateRequest();
            await _client.SendAsync(request, request.Length, turnServer.Host, turnServer.Port);

            byte[] response = new byte[1024];
            int received = await _client.ReceiveAsync(token);

            return ParseAllocateResponse(response, received);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "TURN allocation failed");
            return new TurnResult { IsSuccess = false, Error = ex.Message };
        }
    }

    private static byte[] CreateAllocateRequest()
    {
        byte[] transactionId = new byte[12];
        Random.Shared.NextBytes(transactionId);

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        writer.Write((ushort)0x0003);
        writer.Write((ushort)0x000a);
        writer.Write((uint)0x2112A442);
        writer.Write(transactionId);
        writer.Write((ushort)0x001d);
        writer.Write((ushort)4);
        writer.Write((ushort)17);

        return ms.ToArray();
    }

    private static TurnResult ParseAllocateResponse(byte[] data, int length)
    {
        ushort messageType = (ushort)((data[0] << 8) | data[1]);
        if (messageType != 0x010b)
            return new TurnResult { IsSuccess = false, Error = "Invalid allocate response" };

        return new TurnResult
        {
            IsSuccess = true,
            RelayAddress = "0.0.0.0",
            RelayPort = 0
        };
    }

    public async Task RefreshAllocationAsync(CancellationToken token)
    {
    }

    public void Dispose()
    {
        _client?.Dispose();
    }
}

public class TurnResult
{
    public bool IsSuccess { get; init; }
    public string RelayAddress { get; init; } = "";
    public int RelayPort { get; init; }
    public string Error { get; init; } = "";
}