namespace RTSharp.Daemon.Services.ForwardProxy;

public sealed record TrackerProxyOptions
{
    /// <summary>
    /// Forward proxy enabled
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// SOCKS5 proxy end points, used when systemd doesn't pass the "tracker-proxy" sockets
    /// </summary>
    public string[] Listen { get; init; } = [];

    /// <summary>
    /// System CA bundle that is combined with the proxy CA into the bundle the torrent clients trust
    /// </summary>
    public string SystemCaBundle { get; init; } = "/etc/ssl/certs/ca-certificates.crt";

    /// <summary>
    /// Local address the proxy binds its IPv4 tracker connections and UDP datagrams to
    /// </summary>
    public string? BindIPv4 { get; init; }

    /// <summary>
    /// Local address the proxy binds its IPv6 tracker connections and UDP datagrams to
    /// </summary>
    public string? BindIPv6 { get; init; }
}
