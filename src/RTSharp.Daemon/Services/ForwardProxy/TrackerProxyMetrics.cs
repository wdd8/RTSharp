using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;

using RTSharp.Daemon.Services.Prometheus;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// Counters of the tracker proxy, split into what the torrent clients send to the proxy (incoming)
/// and what the proxy sends to the trackers (outgoing)
/// </summary>
public sealed class TrackerProxyMetrics
{
    private readonly record struct ConnectKey(string Scheme, string Result);
    private readonly record struct IncomingKey(string Tracker, string Type, string Scheme, string Result);
    private readonly record struct UdpKey(string Tracker, string Type, string Direction, string Family, string Result);
    private readonly record struct DnsPreferenceKey(string Tracker, string Result);
    private readonly record struct OutgoingKey(string Tracker, string Type, string Protocol, string Family, string Result);
    private readonly record struct ErrorKey(string Tracker, string Error);
    private readonly record struct DurationKey(string Tracker, string Protocol);
    private readonly record struct ConnectionKey(string Tracker, string Family);

    private sealed class Duration
    {
        public long Count;
        public long Ticks;
    }

    private readonly ConcurrentDictionary<ConnectKey, StrongBox<long>> Connects = new();
    private readonly ConcurrentDictionary<IncomingKey, StrongBox<long>> IncomingRequests = new();
    private readonly ConcurrentDictionary<OutgoingKey, StrongBox<long>> OutgoingRequests = new();
    private readonly ConcurrentDictionary<ErrorKey, StrongBox<long>> OutgoingErrors = new();
    private readonly ConcurrentDictionary<DurationKey, Duration> OutgoingDurations = new();
    private readonly ConcurrentDictionary<ConnectionKey, StrongBox<long>> ConnectionsOpened = new();
    private readonly ConcurrentDictionary<ConnectionKey, StrongBox<long>> ConnectionsOpen = new();
    private readonly ConcurrentDictionary<UdpKey, StrongBox<long>> UdpDatagrams = new();
    private readonly ConcurrentDictionary<DnsPreferenceKey, StrongBox<long>> DnsPreferences = new();
    private long UdpAssociationsOpen;

    private static void Increment<TKey>(ConcurrentDictionary<TKey, StrongBox<long>> Values, TKey Key, long Value = 1) where TKey : notnull =>
        Interlocked.Add(ref Values.GetOrAdd(Key, static _ => new StrongBox<long>()).Value, Value);

    private static string TrackerLabel(string Host) => Host.Trim('[', ']').ToLowerInvariant();

    public static string FormatProtocol(Version Version) => Version.Major >= 2 ? $"HTTP/{Version.Major}" : $"HTTP/{Version.Major}.{Version.Minor}";

    public static string FormatFamily(AddressFamily Family) => Family == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4";

    public static string RequestType(string? Path)
    {
        var segment = Path.AsSpan(Path.AsSpan().LastIndexOf('/') + 1);
        if (segment.StartsWith("announce", StringComparison.OrdinalIgnoreCase))
            return "announce";
        if (segment.StartsWith("scrape", StringComparison.OrdinalIgnoreCase))
            return "scrape";
        return "other";
    }

    /// <summary>
    /// A SOCKS5 connection torrent client opened, or tried to open. <paramref name="Scheme"/> is empty when it never got a granted CONNECT.
    /// </summary>
    public void Connect(string Scheme, string Result) => Increment(Connects, new ConnectKey(Scheme, Result));

    /// <summary>
    /// A request torrent client sent inside a CONNECT and how the proxy answered it
    /// </summary>
    public void Incoming(string Tracker, string Type, string Scheme, string Result) =>
        Increment(IncomingRequests, new IncomingKey(TrackerLabel(Tracker), Type, Scheme, Result));

    /// <summary>
    /// A datagram relayed between a torrent client and UDP tracker
    /// </summary>
    public void Udp(string Tracker, string Type, string Direction, AddressFamily Family, string Result) =>
        Increment(UdpDatagrams, new UdpKey(TrackerLabel(Tracker), Type, Direction, FormatFamily(Family), Result));

    public void UdpAssociationOpened() => Interlocked.Increment(ref UdpAssociationsOpen);

    public void UdpAssociationClosed() => Interlocked.Decrement(ref UdpAssociationsOpen);

    /// <summary>
    /// How the BEP-34 record of a tracker host decided a connection or datagram
    /// </summary>
    public void DnsPreference(string Tracker, string Result) => Increment(DnsPreferences, new DnsPreferenceKey(TrackerLabel(Tracker), Result));

    /// <summary>
    /// A request the proxy sent to a tracker
    /// </summary>
    public void Outgoing(string Tracker, string Type, string Protocol, AddressFamily Family, string Result, string? Error, long ElapsedTicks)
    {
        Tracker = TrackerLabel(Tracker);
        Increment(OutgoingRequests, new OutgoingKey(Tracker, Type, Protocol, FormatFamily(Family), Result));

        if (Error != null) {
            Increment(OutgoingErrors, new ErrorKey(Tracker, Error));
            return;
        }

        var duration = OutgoingDurations.GetOrAdd(new DurationKey(Tracker, Protocol), static _ => new Duration());
        Interlocked.Increment(ref duration.Count);
        Interlocked.Add(ref duration.Ticks, ElapsedTicks);
    }

    /// <summary>
    /// Wraps a new connection to a tracker so it's counted while it's open
    /// </summary>
    public Stream TrackConnection(Socket Socket, string Tracker, AddressFamily Family)
    {
        var key = new ConnectionKey(TrackerLabel(Tracker), FormatFamily(Family));
        Increment(ConnectionsOpened, key);
        Increment(ConnectionsOpen, key);
        return new TrackedNetworkStream(Socket, () => Increment(ConnectionsOpen, key, -1));
    }

    private sealed class TrackedNetworkStream(Socket Socket, Action OnClose) : NetworkStream(Socket, ownsSocket: true)
    {
        private int Closed;

        protected override void Dispose(bool Disposing)
        {
            if (Interlocked.Exchange(ref Closed, 1) == 0)
                OnClose();
            base.Dispose(Disposing);
        }
    }

    public void Render(StringBuilder Sb)
    {
        Header(Sb, "rtsharp_tracker_proxy_incoming_connects_total", "counter",
            "SOCKS5 CONNECTs of the torrent clients to the proxy, by the scheme spoken inside (empty when no CONNECT was granted) and result (intercepted, unauthorized, malformed, denied, untrusted_ca, tls_failed).");
        foreach (var (key, value) in Connects)
            Sample(Sb, "rtsharp_tracker_proxy_incoming_connects_total", value.Value, ("scheme", key.Scheme), ("result", key.Result));

        Header(Sb, "rtsharp_tracker_proxy_incoming_requests_total", "counter",
            "Requests sent by the torrent clients inside the CONNECTs, by tracker host, request type, tracker scheme and result (success, tracker_error, proxy_error, rejected).");
        foreach (var (key, value) in IncomingRequests)
            Sample(Sb, "rtsharp_tracker_proxy_incoming_requests_total", value.Value, ("tracker", key.Tracker), ("type", key.Type), ("scheme", key.Scheme), ("result", key.Result));

        Header(Sb, "rtsharp_tracker_proxy_udp_datagrams_total", "counter",
            "Datagrams of the SOCKS5 UDP relay, by tracker host (empty for datagrams that aren't BEP-15 tracker traffic, such as DHT), type (connect, announce, scrape, other), direction (out to the tracker, in from it), address family and result (forwarded, tracker_error, denied, unresolved, dropped, failed).");
        foreach (var (key, value) in UdpDatagrams)
            Sample(Sb, "rtsharp_tracker_proxy_udp_datagrams_total", value.Value, ("tracker", key.Tracker), ("type", key.Type), ("direction", key.Direction), ("family", key.Family), ("result", key.Result));

        Header(Sb, "rtsharp_tracker_proxy_udp_associations_open", "gauge",
            "SOCKS5 UDP associations of the torrent clients that are open now.");
        Sb.Append("rtsharp_tracker_proxy_udp_associations_open ").Append(Interlocked.Read(ref UdpAssociationsOpen).ToString(CultureInfo.InvariantCulture)).AppendLine();

        Header(Sb, "rtsharp_tracker_proxy_dns_preferences_total", "counter",
            "BEP-34 DNS tracker preferences applied to CONNECTs and datagrams, by tracker host and result (allow, redirect, deny, none, lookup_failed).");
        foreach (var (key, value) in DnsPreferences)
            Sample(Sb, "rtsharp_tracker_proxy_dns_preferences_total", value.Value, ("tracker", key.Tracker), ("result", key.Result));

        Header(Sb, "rtsharp_tracker_proxy_outgoing_requests_total", "counter",
            "Requests sent by the proxy to the trackers, by tracker host, request type, protocol between the proxy and the tracker, address family and result (success, http_error, failed).");
        foreach (var (key, value) in OutgoingRequests)
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_requests_total", value.Value, ("tracker", key.Tracker), ("type", key.Type), ("protocol", key.Protocol), ("family", key.Family), ("result", key.Result));

        Header(Sb, "rtsharp_tracker_proxy_outgoing_errors_total", "counter",
            "Failed requests from the proxy to the trackers, by tracker host and error.");
        foreach (var (key, value) in OutgoingErrors)
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_errors_total", value.Value, ("tracker", key.Tracker), ("error", key.Error));

        Header(Sb, "rtsharp_tracker_proxy_outgoing_request_duration_seconds", "summary",
            "Time of the requests from the proxy to the trackers that got a response, by tracker host and protocol between the proxy and the tracker.");
        foreach (var (key, value) in OutgoingDurations) {
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_request_duration_seconds_sum", (double)Interlocked.Read(ref value.Ticks) / Stopwatch.Frequency, ("tracker", key.Tracker), ("protocol", key.Protocol));
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_request_duration_seconds_count", Interlocked.Read(ref value.Count), ("tracker", key.Tracker), ("protocol", key.Protocol));
        }

        Header(Sb, "rtsharp_tracker_proxy_outgoing_connections_opened_total", "counter",
            "Connections opened by the proxy to the trackers, by tracker host and address family. Fewer connections than outgoing requests means connections are reused.");
        foreach (var (key, value) in ConnectionsOpened)
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_connections_opened_total", value.Value, ("tracker", key.Tracker), ("family", key.Family));

        Header(Sb, "rtsharp_tracker_proxy_outgoing_connections_open", "gauge",
            "Connections from the proxy to the trackers that are open now, by tracker host and address family.");
        foreach (var (key, value) in ConnectionsOpen)
            Sample(Sb, "rtsharp_tracker_proxy_outgoing_connections_open", value.Value, ("tracker", key.Tracker), ("family", key.Family));
    }

    private static void Header(StringBuilder Sb, string Name, string Type, string Help)
    {
        Sb.Append("# HELP ").Append(Name).Append(' ').AppendLine(Help);
        Sb.Append("# TYPE ").Append(Name).Append(' ').AppendLine(Type);
    }

    private static void Sample(StringBuilder Sb, string Name, double Value, params ReadOnlySpan<(string Label, string Value)> Labels)
    {
        Sb.Append(Name).Append('{');
        for (var i = 0; i < Labels.Length; i++) {
            if (i != 0)
                Sb.Append(',');
            Sb.Append(Labels[i].Label).Append("=\"");
            PrometheusMetricsService.AppendEscapedLabelValue(Sb, Labels[i].Value);
            Sb.Append('"');
        }
        Sb.Append("} ").Append(Value.ToString(CultureInfo.InvariantCulture)).AppendLine();
    }
}
