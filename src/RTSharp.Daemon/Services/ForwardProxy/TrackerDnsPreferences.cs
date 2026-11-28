using System.Globalization;
using System.Net;
using System.Net.Sockets;

using DnsClient;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// BEP-34 DNS tracker preferences ("BITTORRENT UDP:1337 TCP:80" TXT records of the tracker host) and the name
/// lookups of the UDP relay
/// </summary>
public sealed class TrackerDnsPreferences(ILogger<TrackerDnsPreferences> Logger, TrackerProxyMetrics Metrics)
{
    private sealed record Preference(bool Deny, List<int> TcpPorts, List<int> UdpPorts);

    private readonly LookupClient Client = new(new LookupClientOptions {
        UseCache = true,
        // Preferences rarely change, and most trackers have no record, which caches as a failed result
        MinimumCacheTimeout = TimeSpan.FromHours(1),
        CacheFailedResults = true,
        FailedResultsCacheDuration = TimeSpan.FromHours(1),
        Timeout = TimeSpan.FromSeconds(2),
        Retries = 1,
        ThrowDnsErrors = false
    });

    /// <summary>
    /// The port to reach <paramref name="Host"/> at over TCP or UDP, null if its BEP-34 record forbids that protocol
    /// </summary>
    public async ValueTask<int?> GetPortAsync(string Host, int Port, bool Udp, CancellationToken CancellationToken)
    {
        Preference? preference;
        try {
            preference = await LookupAsync(Host, CancellationToken);
        } catch (Exception ex) when (ex is DnsResponseException or OperationCanceledException && !CancellationToken.IsCancellationRequested) {
            Logger.LogDebug(ex, "BEP-34 lookup of {Host} failed, using port {Port}", Host, Port);
            Metrics.DnsPreference(Host, "lookup_failed");
            return Port;
        }

        if (preference == null) {
            Metrics.DnsPreference(Host, "none");
            return Port;
        }

        var ports = Udp ? preference.UdpPorts : preference.TcpPorts;
        if (preference.Deny || ports.Count == 0) {
            Logger.LogDebug("{Host} denies {Protocol} by its BEP-34 record", Host, Udp ? "UDP" : "TCP");
            Metrics.DnsPreference(Host, "deny");
            return null;
        }

        if (ports[0] == Port) {
            Metrics.DnsPreference(Host, "allow");
            return Port;
        }

        Logger.LogDebug("{Host} prefers {Protocol} port {Preferred} over {Port} by its BEP-34 record", Host, Udp ? "UDP" : "TCP", ports[0], Port);
        Metrics.DnsPreference(Host, "redirect");
        return ports[0];
    }

    private async Task<Preference?> LookupAsync(string Host, CancellationToken CancellationToken)
    {
        var response = await Client.QueryAsync(Host, QueryType.TXT, cancellationToken: CancellationToken);
        if (response.HasError)
            return null;

        foreach (var record in response.Answers.TxtRecords()) {
            var tokens = String.Concat(record.Text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || !tokens[0].Equals("BITTORRENT", StringComparison.OrdinalIgnoreCase))
                continue;

            var preference = new Preference(false, [], []);
            foreach (var token in tokens.AsSpan(1)) {
                if (token.Equals("DENY", StringComparison.OrdinalIgnoreCase))
                    return preference with { Deny = true };

                var colon = token.IndexOf(':');
                if (colon < 0 || !ushort.TryParse(token.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
                    continue;

                var protocol = token.AsSpan(0, colon);
                if (protocol.Equals("TCP", StringComparison.OrdinalIgnoreCase))
                    preference.TcpPorts.Add(port);
                else if (protocol.Equals("UDP", StringComparison.OrdinalIgnoreCase))
                    preference.UdpPorts.Add(port);
            }
            return preference;
        }

        return null;
    }

    /// <summary>
    /// Addresses of <paramref name="Host"/> in <paramref name="Family"/> from the system resolver, like the tracker
    /// connections get them. Empty if it has none or the lookup failed.
    /// </summary>
    public async ValueTask<IPAddress[]> ResolveAsync(string Host, AddressFamily Family, CancellationToken CancellationToken)
    {
        try {
            return await Dns.GetHostAddressesAsync(Host, Family, CancellationToken);
        } catch (SocketException ex) {
            Logger.LogDebug("Lookup of {Host} failed: {Error}", Host, ex.SocketErrorCode);
            return [];
        }
    }
}
