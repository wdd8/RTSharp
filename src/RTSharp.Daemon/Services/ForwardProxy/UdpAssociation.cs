using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;

using Microsoft.Extensions.Caching.Memory;

using Socks5.Models;
using Socks5.Utils;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// SOCKS5 UDP ASSOCIATE handling
/// </summary>
public sealed class UdpAssociation : IDisposable
{
    private const ulong BEP15_PROTOCOL_ID = 0x41727101980;
    // Fits any UDP payload, the length field of the UDP header is 16 bits
    private const int BUFFER_SIZE = ushort.MaxValue;
    private static readonly TimeSpan IdleDestination = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A destination the client sent to, with the address as the client gave it (<see cref="IPEndPoint"/> or
    /// <see cref="DnsEndPoint"/>), which the replies carry back
    /// </summary>
    private sealed class Destination(EndPoint Requested)
    {
        public readonly EndPoint Requested = Requested;
        public volatile bool IsTracker;

        public string TrackerLabel => !IsTracker ? "" : Requested is DnsEndPoint dns ? dns.Host : ((IPEndPoint)Requested).Address.ToString();
    }

    private readonly Socket Source;
    private readonly Socket Egress;
    private readonly IPEndPoint TargetEndpoint;
    private readonly AddressFamily DefaultAddressFamily;
    private readonly TrackerDnsPreferences TrackerPreferences;
    private readonly TrackerProxyMetrics Metrics;
    private readonly ILogger Logger;
    private readonly CancellationTokenSource Closed = new();
    private readonly MemoryCache Destinations = new(new MemoryCacheOptions());

    public UdpAssociation(IPAddress LocalEndpoint,
        IPEndPoint TargetEndpoint,
        AddressFamily DefaultAddressFamily,
        IPAddress? BindIPv4, IPAddress? BindIPv6,
        TrackerDnsPreferences Preferences,
        TrackerProxyMetrics Metrics,
        ILogger Logger)
    {
        this.TargetEndpoint = TargetEndpoint;
        this.DefaultAddressFamily = DefaultAddressFamily;
        this.TrackerPreferences = Preferences;
        this.Metrics = Metrics;
        this.Logger = Logger;

        Source = new Socket(LocalEndpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        Socket? egress = null;
        try {
            Source.Bind(new IPEndPoint(LocalEndpoint, 0));
            egress = new Socket(DefaultAddressFamily, SocketType.Dgram, ProtocolType.Udp);
            egress.Bind(new IPEndPoint(DefaultAddressFamily == AddressFamily.InterNetworkV6 ? BindIPv6 ?? IPAddress.IPv6Any : BindIPv4 ?? IPAddress.Any, 0));
        } catch {
            egress?.Dispose();
            Source.Dispose();
            throw;
        }
        Egress = egress;
    }

    /// <summary>
    /// BND of the UDP ASSOCIATE reply
    /// </summary>
    public ServerBound Bound
    {
        get {
            var endPoint = (IPEndPoint)Source.LocalEndPoint!;
            // libtorrent-rasterbar never activates an association with an IPv6 BND.ADDR. Given a domain name, it skips
            // it and sends to BND.PORT at the address it reached the proxy at, which is the address the relay listens on.
            // The name mustn't parse as an IP address, Pack.ServerReply would send it as one.
            return endPoint.AddressFamily == AddressFamily.InterNetworkV6 ?
                new ServerBound { Domain = "localhost", Port = (ushort)endPoint.Port } :
                new ServerBound { Address = endPoint.Address, Port = (ushort)endPoint.Port };
        }
    }

    /// <summary>
    /// Relays until the control connection ends. The control connection carries nothing else.
    /// </summary>
    public async Task RunAsync(PipeReader Control, CancellationToken CancellationToken)
    {
        Metrics.UdpAssociationOpened();
        Logger.LogDebug("UDP association of {Client} relaying at {Relay}", TargetEndpoint.Address, Source.LocalEndPoint);

        using var registration = CancellationToken.Register(Closed.Cancel);
        var relay = ReceiveFromClientAsync();

        try {
            while (true) {
                var result = await Control.ReadAsync(Closed.Token);
                Control.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted || result.IsCanceled)
                    break;
            }
        } catch (Exception ex) when (ex is OperationCanceledException or IOException) {
        } finally {
            Closed.Cancel();
            Source.Dispose();
            await relay;
            Metrics.UdpAssociationClosed();
            Logger.LogDebug("UDP association of {Client} closed", TargetEndpoint.Address);
        }
    }

    private async Task ReceiveFromClientAsync()
    {
        var buffer = new byte[BUFFER_SIZE];
        var any = new IPEndPoint(Source.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

        IPEndPoint? client = null;
        Task? replies = null;

        try {
            while (true) {
                SocketReceiveFromResult result;
                try {
                    result = await Source.ReceiveFromAsync(buffer, SocketFlags.None, any, Closed.Token);
                } catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) {
                    continue;
                } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) {
                    return;
                }

                var from = (IPEndPoint)result.RemoteEndPoint;
                if (client == null && from.Address.Equals(TargetEndpoint.Address) && (TargetEndpoint.Port == 0 || from.Port == TargetEndpoint.Port)) {
                    // The first datagram decides the port of the client, RFC 1928 lets the client leave it out of the request
                    client = from;
                    replies = ReceiveFromTargetsAsync(client);
                }

                if (!from.Equals(client)) {
                    Metrics.Udp("", "other", "out", DefaultAddressFamily, "dropped");
                    continue;
                }

                Socks5UdpReceivePacket packet;
                try {
                    packet = Unpack.Udp(buffer.AsMemory(0, result.ReceivedBytes));
                } catch (Exception ex) {
                    Logger.LogDebug(ex, "Dropped malformed SOCKS5 datagram from {Client}", from);
                    Metrics.Udp("", "other", "out", DefaultAddressFamily, "dropped");
                    continue;
                }

                if (packet.Fragment != 0) {
                    Metrics.Udp("", "other", "out", DefaultAddressFamily, "dropped");
                    continue;
                }

                EndPoint requested = packet.Address != null ? new IPEndPoint(packet.Address, packet.Port) : new DnsEndPoint(packet.Domain!, packet.Port);
                var address = packet.Address ?? (IPAddress.TryParse(packet.Domain, out var literal) ? literal : null);
                if (address != null) {
                    var target = new IPEndPoint(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, packet.Port);
                    await SendAsync(target, requested, packet.Data);
                } else {
                    // Name lookups mustn't hold up the other datagrams, so the payload leaves the receive buffer
                    var host = packet.Domain!;
                    var hostPort = packet.Port;
                    var payload = packet.Data.ToArray(); // copy
                    _ = Task.Run(async () => {
                        try {
                            var port = await TrackerPreferences.GetPortAsync(host, hostPort, Udp: true, Closed.Token);
                            if (port == null) {
                                Metrics.Udp(host, RequestType(payload, true), "out", DefaultAddressFamily, "denied");
                                return;
                            }

                            var addresses = await TrackerPreferences.ResolveAsync(host, DefaultAddressFamily, Closed.Token);
                            if (addresses.Length == 0) {
                                Logger.LogDebug("Dropped datagram to {Host}: no {Family} address", host, DefaultAddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4");
                                Metrics.Udp(host, RequestType(payload, true), "out", DefaultAddressFamily, "unresolved");
                                return;
                            }

                            await SendAsync(new IPEndPoint(addresses[0], port.Value), requested, payload);
                        } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) {
                            // The association closed during the lookup
                        }
                    });
                }
            }
        } finally {
            Egress.Dispose();
            if (replies != null)
                await replies;
        }
    }

    private async ValueTask SendAsync(IPEndPoint Target, EndPoint Requested, ReadOnlyMemory<byte> Payload)
    {
        if (Target.AddressFamily != DefaultAddressFamily) {
            Logger.LogDebug("Dropped {Length} byte datagram to {Target}: the association relays {Family} only", Payload.Length, Target, DefaultAddressFamily);
            Metrics.Udp("", "other", "out", Target.AddressFamily, "dropped");
            return;
        }

        // Only unicast destinations
        var address = Target.Address;
        var unspecified = address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        var broadcast = address.Equals(IPAddress.Broadcast);
        // ff00::/8 / 224.0.0.0/4
        var multicast = address.IsIPv6Multicast || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] is >= 224 and < 240);
        if (Target.Port == 0 || unspecified || broadcast || multicast) {
            Logger.LogDebug("Dropped {Length} byte datagram to {Target}: not a unicast destination", Payload.Length, Target);
            Metrics.Udp("", "other", "out", Target.AddressFamily, "dropped");
            return;
        }

        var destination = Destinations.GetOrCreate(Target, entry => {
            entry.SlidingExpiration = IdleDestination;
            return new Destination(Requested);
        })!;

        var span = Payload.Span;
        if (span.Length >= 16 && BinaryPrimitives.ReadUInt64BigEndian(span) /* protocol_id */ == BEP15_PROTOCOL_ID && BinaryPrimitives.ReadUInt32BigEndian(span[8..]) /* action */ == 0 /* connect */)
            destination.IsTracker = true;
        var type = RequestType(span, destination.IsTracker);

        try {
            await Egress.SendToAsync(Payload, SocketFlags.None, Target, Closed.Token);
            Metrics.Udp(destination.TrackerLabel, type, "out", Target.AddressFamily, "forwarded");
        } catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) {
            if (Closed.IsCancellationRequested)
                return;
            Logger.LogDebug(ex, "Failed to send datagram to {Target}", Target);
            Metrics.Udp(destination.TrackerLabel, type, "out", Target.AddressFamily, "failed");
        }
    }

    private async Task ReceiveFromTargetsAsync(IPEndPoint Client)
    {
        var buffer = new byte[BUFFER_SIZE];
        // Room for the payload and the longest SOCKS5 UDP header
        var packed = new byte[BUFFER_SIZE + 262];
        var any = new IPEndPoint(DefaultAddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);

        while (true) {
            SocketReceiveFromResult result;
            try {
                result = await Egress.ReceiveFromAsync(buffer, SocketFlags.None, any, Closed.Token);
            } catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset) {
                continue;
            } catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) {
                return;
            }

            if (Destinations.Get(result.RemoteEndPoint) is not Destination destination) {
                Metrics.Udp("", "other", "in", DefaultAddressFamily, "dropped");
                continue;
            }

            var payload = buffer.AsSpan(0, result.ReceivedBytes);
            var action = destination.IsTracker && payload.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(payload) : uint.MaxValue;
            var type = ActionType(action);
            var outcome = action == 3 ? "tracker_error" : "forwarded";

            var length = destination.Requested switch {
                DnsEndPoint dns => Pack.Udp(packed, dns.Host, null, (ushort)dns.Port, payload),
                IPEndPoint ip => Pack.Udp(packed, null, ip.Address, (ushort)ip.Port, payload),
                _ => throw new UnreachableException()
            };
            try {
                await Source.SendToAsync(packed.AsMemory(0, length), SocketFlags.None, Client, Closed.Token);
                Metrics.Udp(destination.TrackerLabel, type, "in", DefaultAddressFamily, outcome);
            } catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException) {
                if (Closed.IsCancellationRequested)
                    return;
                Logger.LogDebug(ex, "Failed to relay datagram from {Source} to {Client}", result.RemoteEndPoint, Client);
                Metrics.Udp(destination.TrackerLabel, type, "in", DefaultAddressFamily, "failed");
            }
        }
    }

    /// <summary>
    /// BEP-15 request type by the action that follows the connection id
    /// </summary>
    private static string RequestType(ReadOnlySpan<byte> Payload, bool IsTracker) =>
        IsTracker && Payload.Length >= 16 ? ActionType(BinaryPrimitives.ReadUInt32BigEndian(Payload[8..])) : "other";

    private static string ActionType(uint Action) => Action switch {
        0 => "connect",
        1 => "announce",
        2 => "scrape",
        _ => "other"
    };

    public void Dispose()
    {
        Closed.Cancel();
        Destinations.Dispose();
        Source.Dispose();
        Egress.Dispose();
    }
}
