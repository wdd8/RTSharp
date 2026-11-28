using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

using Mono.Unix.Native;

using RTSharp.Daemon.Utils;

using Socks5.Enums;
using Socks5.Exceptions;
using Socks5.Models;
using Socks5.Servers;

using Yarp.ReverseProxy.Forwarder;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// Target of the SOCKS5 CONNECT a request arrived through. <paramref name="Authority"/> has the port BEP-34 chose.
/// </summary>
public sealed record ConnectTarget(string Authority, bool Https, AddressFamily EgressFamily);

/// <summary>
/// SOCKS5 proxy for the tracker traffic of the torrent clients. It intercepts connections and applies various optimizations
/// like forcing keep-alive or upgrading to HTTP/2.
/// </summary>
public sealed class ForwardProxyService : IHostedService, IDisposable
{
    public const string Username = "rtsharp";
    private const string ProxySocketName = "tracker-proxy";
    private const byte TlsHandshakeRecord = 0x16;

    private static readonly ForwarderRequestConfig HttpRequestConfig = new() {
        Version = HttpVersion.Version11,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher
    };
    /*
     * HTTP/3 is left out because QUIC connections can't be pinned to the egress family or bind address,
     * which would announce the wrong address family to the tracker
     */
    private static readonly ForwarderRequestConfig HttpsRequestConfig = new() {
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };

    // BND of replies that have no bound address to report
    private static readonly ServerBound Unbound = new() { Address = IPAddress.Any, Port = 0 };

    private sealed record Listener(ulong? Handle, IPEndPoint EndPoint);

    // HttpContext.Items key of the HTTP version the tracker answered with
    private static readonly object UpstreamVersionKey = new();

    private readonly IServiceProvider Services;
    private readonly ILoggerFactory LoggerFactory;
    private readonly IHttpContextFactory ContextFactory;
    private readonly ILogger<ForwardProxyService> Logger;
    private readonly IHttpForwarder HttpForwarder;
    private readonly InterceptedTransport Intercepted;
    private readonly TrackerProxyMetrics Metrics;
    private readonly TrackerDnsPreferences TrackerPreferences;
    private readonly ForwardProxyCertificates Certificates;
    private readonly List<Listener> Listeners;
    private readonly IPAddress? BindIPv4;
    private readonly IPAddress? BindIPv6;
    private readonly HttpMessageInvoker IPv4Client;
    private readonly HttpMessageInvoker IPv6Client;
    private readonly HttpTransformer Transformer = new ProxyTransformer();
    private readonly UsernamePassword? Credential;
    private KestrelServer? Server;

    /// <summary>
    /// Port of the proxy listener, null when the proxy isn't listening
    /// </summary>
    public int? Port { get; }

    public string Password { get; } = "";

    /// <summary>
    /// URL of the proxy for a torrent client that reaches the daemon at <paramref name="Host"/>. socks5h makes curl
    /// leave the name lookup to the proxy, which is where BEP-34 is applied.
    /// </summary>
    public string GetProxyUrl(string Host) =>
        $"socks5h://{Username}:{Password}@{(IPAddress.TryParse(Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{Host}]" : Host)}:{Port}";

    public string BundlePath => Certificates.BundlePath;

    public ForwardProxyService(IOptions<TrackerProxyOptions> Options, IServiceProvider Services, ILoggerFactory LoggerFactory, IHttpContextFactory ContextFactory, ILogger<ForwardProxyService> Logger,
        IHttpForwarder HttpForwarder, InterceptedTransport Intercepted, TrackerProxyMetrics Metrics, TrackerDnsPreferences TrackerPreferences)
    {
        this.Services = Services;
        this.LoggerFactory = LoggerFactory;
        this.ContextFactory = ContextFactory;
        this.Logger = Logger;
        this.HttpForwarder = HttpForwarder;
        this.Intercepted = Intercepted;
        this.Metrics = Metrics;
        this.TrackerPreferences = TrackerPreferences;

        var options = Options.Value;
        var directory = Path.Combine(Paths.GetStateDirectory(), "tracker-proxy");

        Certificates = new ForwardProxyCertificates(directory, options.SystemCaBundle, Logger);
        Listeners = DiscoverListeners(options);
        Port = Listeners.FirstOrDefault()?.EndPoint.Port;

        if (Listeners.Count != 0) {
            Password = LoadOrCreatePassword(directory);
            Credential = new UsernamePassword { UserName = Username, Password = Password };
        }

        BindIPv4 = String.IsNullOrEmpty(options.BindIPv4) ? null : IPAddress.Parse(options.BindIPv4);
        BindIPv6 = String.IsNullOrEmpty(options.BindIPv6) ? null : IPAddress.Parse(options.BindIPv6);
        IPv4Client = CreateClient(AddressFamily.InterNetwork, BindIPv4, Metrics);
        IPv6Client = CreateClient(AddressFamily.InterNetworkV6, BindIPv6, Metrics);
    }

    private List<Listener> DiscoverListeners(TrackerProxyOptions Options)
    {
        var ret = new List<Listener>();

        if (Environment.GetEnvironmentVariable("LISTEN_PID") == Environment.ProcessId.ToString(CultureInfo.InvariantCulture) &&
            int.TryParse(Environment.GetEnvironmentVariable("LISTEN_FDS"), NumberStyles.None, CultureInfo.InvariantCulture, out var count)) {
            var names = Environment.GetEnvironmentVariable("LISTEN_FDNAMES")?.Split(':') ?? [];

            Environment.SetEnvironmentVariable("LISTEN_PID", null);
            Environment.SetEnvironmentVariable("LISTEN_FDS", null);
            Environment.SetEnvironmentVariable("LISTEN_FDNAMES", null);

            for (var i = 0; i < count; i++) {
                var handle = 3 + i;
                var name = i < names.Length ? names[i] : "";

                if (Syscall.fcntl(handle, FcntlCommand.F_SETFD, 1 /* FD_CLOEXEC */) != 0)
                    Logger.LogWarning("Failed to set close-on-exec on systemd socket {Handle}: {Error}", handle, Syscall.GetLastError());

                if (name != ProxySocketName) {
                    Logger.LogWarning("Ignoring systemd socket {Handle} \"{Name}\"", handle, name);
                    continue;
                }

                using var socket = new Socket(new SafeSocketHandle(handle, ownsHandle: false));
                if (socket.SocketType != SocketType.Stream || socket.LocalEndPoint is not IPEndPoint endPoint) {
                    Logger.LogWarning("Ignoring systemd socket {Handle} \"{Name}\": not a TCP socket", handle, name);
                    continue;
                }

                ret.Add(new Listener((ulong)handle, endPoint));
            }
        }

        if (!Options.Enabled) {
            if (ret.Count != 0)
                Logger.LogWarning("Tracker proxy is disabled. Ignoring the tracker proxy sockets");
            return [];
        }

        if (ret.Count == 0)
            ret.AddRange(Options.Listen.Select(x => new Listener(null, IPEndPoint.Parse(x))));

        if (ret.DistinctBy(x => x.EndPoint.Port).Count() > 1) {
            Logger.LogError("Port mismatch in tracker proxy listeners. Please use the same port for all endpoints.");
            return [];
        }

        return ret;
    }

    private static string LoadOrCreatePassword(string Directory)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, "password");

        if (File.Exists(path))
            return File.ReadAllText(path).Trim();

        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        using (var fs = new FileStream(path, new FileStreamOptions {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite
        })) {
            fs.Write(Encoding.ASCII.GetBytes(password));
        }
        return password;
    }

    private static HttpMessageInvoker CreateClient(AddressFamily Family, IPAddress? Bind, TrackerProxyMetrics Metrics) => new(new SocketsHttpHandler {
        UseProxy = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        EnableMultipleHttp2Connections = true,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        ConnectCallback = async (context, cancellationToken) => {
            var host = context.DnsEndPoint.Host;

            IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, Family, cancellationToken);
            addresses = [.. addresses.Where(x => x.AddressFamily == Family)];

            if (addresses.Length == 0)
                throw new HttpRequestException(HttpRequestError.NameResolutionError, $"{host} has no {(Family == AddressFamily.InterNetwork ? "IPv4" : "IPv6")} address");

            var socket = new Socket(Family, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try {
                if (Bind != null)
                    socket.Bind(new IPEndPoint(Bind, 0));
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return Metrics.TrackConnection(socket, host, Family);
            } catch {
                socket.Dispose();
                throw;
            }
        }
    });

    public async Task StartAsync(CancellationToken CancellationToken)
    {
        if (Listeners.Count == 0)
            return;

        Certificates.Start();

        var options = new KestrelServerOptions { ApplicationServices = Services };

        void configure(ListenOptions Listen) => Listen.Run(HandleSocksConnectionAsync);

        foreach (var listener in Listeners) {
            if (listener.Handle != null)
                options.ListenHandle(listener.Handle.Value, configure);
            else
                options.Listen(listener.EndPoint, configure);
        }
        options.Listen(InterceptedEndPoint.Instance);

        var sockets = new SocketTransportFactory(Options.Create(new SocketTransportOptions()), LoggerFactory);
        Server = new KestrelServer(Options.Create(options), new ProxyTransport(Intercepted, sockets), LoggerFactory);
        await Server.StartAsync(new ProxyApplication(ContextFactory, HandleRequestAsync), CancellationToken);

        foreach (var listener in Listeners)
            Logger.LogInformation("Tracker proxy listening on socks5://{EndPoint}{Source}", listener.EndPoint, listener.Handle == null ? "" : " (systemd)");
        Logger.LogInformation("Tracker proxy URL: {Url}", GetProxyUrl("localhost"));
        Logger.LogInformation("Tracker proxy CA bundle: {Path}", BundlePath);
    }

    public async Task StopAsync(CancellationToken CancellationToken)
    {
        if (Server != null)
            await Server.StopAsync(CancellationToken);
    }

    /// <summary>
    /// Intercepted streams for the intercepted end point, sockets for the SOCKS5 listeners
    /// </summary>
    private sealed class ProxyTransport(InterceptedTransport Intercepted, IConnectionListenerFactory Sockets) : IConnectionListenerFactory
    {
        public ValueTask<IConnectionListener> BindAsync(EndPoint EndPoint, CancellationToken CancellationToken = default) =>
            EndPoint is InterceptedEndPoint ? Intercepted.BindAsync(EndPoint, CancellationToken) : Sockets.BindAsync(EndPoint, CancellationToken);
    }

    /// <summary>
    /// HTTP application of the proxy server, which only receives intercepted requests
    /// </summary>
    private sealed class ProxyApplication(IHttpContextFactory Contexts, RequestDelegate Handler) : IHttpApplication<HttpContext>
    {
        public HttpContext CreateContext(IFeatureCollection ContextFeatures) => Contexts.Create(ContextFeatures);

        public Task ProcessRequestAsync(HttpContext Context) => Handler(Context);

        public void DisposeContext(HttpContext Context, Exception? Exception) => Contexts.Dispose(Context);
    }

    /// <summary>
    /// Reloads the CA and rebuilds the CA bundle
    /// </summary>
    public void Reload()
    {
        if (Listeners.Count != 0)
            Certificates.Reload();
    }

    public static bool IsOwnProxyUrl(string Url) =>
        Uri.TryCreate(Url, UriKind.Absolute, out var uri) &&
        uri.UserInfo.StartsWith(Username + ":", StringComparison.Ordinal);

    private static AddressFamily EgressFamily(IPAddress? Local) =>
        Local is { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;

    private static IPAddress Unmap(IPAddress Address) => Address.IsIPv4MappedToIPv6 ? Address.MapToIPv4() : Address;

    private async Task HandleSocksConnectionAsync(ConnectionContext Connection)
    {
        var socks = new Socks5ServerConnection(Connection.Transport, Credential);

        try {
            await socks.AcceptClientAsync(Connection.ConnectionClosed);
        } catch (Socks5ProtocolErrorException ex) when (ex.Socks5Reply == Socks5Reply.ConnectionNotAllowed) {
            Logger.LogDebug("Rejected SOCKS5 connection from {Remote}: wrong proxy credentials", Connection.RemoteEndPoint);
            Metrics.Connect("", "unauthorized");
            return;
        } catch (Exception ex) when (ex is Socks5ProtocolErrorException or InvalidDataException) {
            Logger.LogDebug("Rejected malformed SOCKS5 connection from {Remote}: {Error}", Connection.RemoteEndPoint, ex.Message);
            Metrics.Connect("", "malformed");
            return;
        } catch (Exception ex) when (ex is OperationCanceledException or IOException) {
            return;
        }

        try {
            switch (socks.Command) {
                case Command.Connect:
                    await HandleConnectAsync(Connection, socks);
                    break;
                case Command.UdpAssociate:
                    await HandleUdpAssociateAsync(Connection, socks);
                    break;
                case Command.Bind:
                    await socks.SendReplyAsync(Socks5Reply.CommandNotSupported, Unbound, Connection.ConnectionClosed);
                    break;
                default:
                    // The client offered no username/password method, or left before its request
                    Logger.LogDebug("Rejected SOCKS5 connection from {Remote}: no proxy credentials", Connection.RemoteEndPoint);
                    Metrics.Connect("", "unauthorized");
                    break;
            }
        } catch (Exception ex) when (ex is OperationCanceledException or IOException) {
        }
    }

    private async Task HandleConnectAsync(ConnectionContext Connection, Socks5ServerConnection Socks)
    {
        var token = Connection.ConnectionClosed;
        var target = Socks.Target;
        var local = Connection.LocalEndPoint as IPEndPoint;

        string host;
        AddressFamily family;
        int port = target.Port;

        if (target.Address != null) {
            target.Address = Unmap(target.Address);
            host = target.Address.ToString();
            family = target.Address.AddressFamily;
        } else if (target.Domain != null && Uri.CheckHostName(target.Domain) == UriHostNameType.Dns) {
            host = target.Domain;
            family = EgressFamily(local?.Address);
        } else {
            Logger.LogDebug("Rejected malformed CONNECT {Domain}:{Port} from {Remote}", target.Domain, port, Connection.RemoteEndPoint);
            Metrics.Connect("", "malformed");
            await Socks.SendReplyAsync(Socks5Reply.AddressTypeNotSupported, Unbound, token);
            return;
        }

        if (IsSelf(host, target.Address, port)) {
            Logger.LogDebug("Rejected CONNECT {Host}:{Port} from {Remote}: self reference", host, port, Connection.RemoteEndPoint);
            Metrics.Connect("", "denied");
            await Socks.SendReplyAsync(Socks5Reply.ConnectionNotAllowed, Unbound, token);
            return;
        }

        if (target.Address == null) {
            if (await TrackerPreferences.GetPortAsync(host, port, Udp: false, token) is not { } preferred) {
                Metrics.Connect("", "denied");
                await Socks.SendReplyAsync(Socks5Reply.ConnectionNotAllowed, Unbound, token);
                return;
            }
            port = preferred;
        }

        var authority = family == AddressFamily.InterNetworkV6 && target.Address != null ? $"[{host}]:{port}" : $"{host}:{port}";
        Logger.LogDebug("CONNECT {Authority} from {Remote}", authority, Connection.RemoteEndPoint);

        // The tracker connection is made per request from the pool, so the CONNECT is granted right away
        await Socks.SendReplyAsync(Socks5Reply.Succeeded, Unbound, token);

        // TLS records start with the handshake type, plain HTTP with a method name
        var input = Connection.Transport.Input;
        var first = await input.ReadAsync(token);
        if (first.Buffer.IsEmpty) {
            input.AdvanceTo(first.Buffer.End);
            return;
        }
        var https = first.Buffer.FirstSpan[0] == TlsHandshakeRecord;
        input.AdvanceTo(first.Buffer.Start);

        var stream = new DuplexStream(input.AsStream(leaveOpen: true), Connection.Transport.Output.AsStream(leaveOpen: true));
        var connectTarget = new ConnectTarget(authority, https, family);

        if (https) {
            await InterceptAsync(stream, connectTarget, host, local, Connection.RemoteEndPoint, token);
        } else {
            Metrics.Connect("http", "intercepted");
            await Intercepted.RunAsync(stream, connectTarget, local, Connection.RemoteEndPoint);
        }
    }

    private bool IsSelf(string Host, IPAddress? Address, int Port)
    {
        var localhost = Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        var loopback = Address != null && IPAddress.IsLoopback(Address);
        var address = Address != null ? Unmap(Address) : null;

        foreach (var listener in Listeners) {
            if (listener.EndPoint.Port != Port)
                continue;
            if (localhost || loopback || listener.EndPoint.Address.Equals(address))
                return true;
        }
        return false;
    }

    private async Task HandleUdpAssociateAsync(ConnectionContext Connection, Socks5ServerConnection Socks)
    {
        var token = Connection.ConnectionClosed;

        if (Connection.LocalEndPoint is not IPEndPoint local || Connection.RemoteEndPoint is not IPEndPoint remote) {
            await Socks.SendReplyAsync(Socks5Reply.GeneralFailure, Unbound, token);
            return;
        }

        UdpAssociation association;
        try {
            association = new UdpAssociation(Unmap(local.Address), new IPEndPoint(Unmap(remote.Address), Socks.Target.Port), EgressFamily(local.Address), BindIPv4, BindIPv6, TrackerPreferences, Metrics, Logger);
        } catch (SocketException ex) {
            Logger.LogWarning(ex, "Failed to open the UDP relay for {Remote}", remote);
            await Socks.SendReplyAsync(Socks5Reply.GeneralFailure, Unbound, token);
            return;
        }

        using (association) {
            await Socks.SendReplyAsync(Socks5Reply.Succeeded, association.Bound, token);
            await association.RunAsync(Connection.Transport.Input, token);
        }
    }

    /// <summary>
    /// Terminates the TLS session of a CONNECT with a certificate of the proxy CA and serves the requests inside it
    /// </summary>
    private async Task InterceptAsync(Stream Inner, ConnectTarget Target, string Host, EndPoint? Local, EndPoint? Remote, CancellationToken CancellationToken)
    {
        var ssl = new SslStream(Inner, leaveInnerStreamOpen: false);

        try {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));

            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                ServerCertificateSelectionCallback = (_, sni) => Certificates.GetHostCertificate(String.IsNullOrEmpty(sni) ? Host : sni),
                ApplicationProtocols = [SslApplicationProtocol.Http11]
            }, timeout.Token);
        } catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException) {
            var description = ex.ToString();
            if (description.Contains("unknown ca", StringComparison.OrdinalIgnoreCase) || description.Contains("bad certificate", StringComparison.OrdinalIgnoreCase)) {
                Logger.LogWarning("Torrent client at {Remote} doesn't trust the tracker proxy CA (CONNECT to {Authority}). Use {Bundle}: rtorrent network.http.cacert, CURL_CA_BUNDLE for Transmission, SSL_CERT_FILE for qBittorrent", Remote, Target.Authority, BundlePath);
                Metrics.Connect("https", "untrusted_ca");
            } else {
                Logger.LogDebug(ex, "TLS handshake of the CONNECT to {Authority} from {Remote} failed", Target.Authority, Remote);
                Metrics.Connect("https", "tls_failed");
            }

            await ssl.DisposeAsync();
            return;
        }

        Metrics.Connect("https", "intercepted");
        await Intercepted.RunAsync(ssl, Target, Local, Remote);
    }

    private async Task HandleRequestAsync(HttpContext Context)
    {
        var target = Context.Features.Get<ConnectTarget>()!;

        if (HttpMethods.IsConnect(Context.Request.Method)) {
            Context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            Metrics.Incoming("", "", target.Https ? "https" : "http", "rejected");
            return;
        }

        var destination = (target.Https ? "https://" : "http://") + target.Authority;
        var family = target.EgressFamily;

        var started = Stopwatch.GetTimestamp();
        var error = await HttpForwarder.SendAsync(Context, destination, family == AddressFamily.InterNetworkV6 ? IPv6Client : IPv4Client, target.Https ? HttpsRequestConfig : HttpRequestConfig, Transformer);
        var elapsed = Stopwatch.GetTimestamp() - started;

        var tracker = new Uri(destination).IdnHost;
        var type = TrackerProxyMetrics.RequestType(Context.Request.Path.Value);
        var upstreamProtocol = Context.Items[UpstreamVersionKey] is Version upstreamVersion ? TrackerProxyMetrics.FormatProtocol(upstreamVersion) : "";
        var trackerFailed = Context.Response.StatusCode >= 400;

        Metrics.Incoming(tracker, type, target.Https ? "https" : "http", error != ForwarderError.None ? "proxy_error" : trackerFailed ? "tracker_error" : "success");
        Metrics.Outgoing(tracker, type, upstreamProtocol, family, error != ForwarderError.None ? "failed" : trackerFailed ? "http_error" : "success",
            error != ForwarderError.None ? error.ToString() : null, elapsed);

        if (error != ForwarderError.None)
            Logger.LogDebug("{Method} {Destination}{Path} from {Remote} ({Family}) failed after {Elapsed:F0} ms: {Error}",
                Context.Request.Method, destination, Context.Request.Path, Context.Connection.RemoteIpAddress, family, Stopwatch.GetElapsedTime(started).TotalMilliseconds, error);
        else
            Logger.LogDebug("{Method} {Destination}{Path} from {Remote} ({Family}) -> {Status} over HTTP/{UpstreamVersion} in {Elapsed:F0} ms",
                Context.Request.Method, destination, Context.Request.Path, Context.Connection.RemoteIpAddress, family, Context.Response.StatusCode, Context.Items[UpstreamVersionKey], Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private sealed class ProxyTransformer : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext HttpContext, HttpRequestMessage ProxyRequest, string DestinationPrefix, CancellationToken CancellationToken)
        {
            await base.TransformRequestAsync(HttpContext, ProxyRequest, DestinationPrefix, CancellationToken);
        }

        public override ValueTask<bool> TransformResponseAsync(HttpContext HttpContext, HttpResponseMessage? ProxyResponse, CancellationToken CancellationToken)
        {
            if (ProxyResponse != null)
                HttpContext.Items[UpstreamVersionKey] = ProxyResponse.Version;
            return base.TransformResponseAsync(HttpContext, ProxyResponse, CancellationToken);
        }
    }

    public void Dispose()
    {
        Server?.Dispose();
        Certificates.Dispose();
        IPv4Client.Dispose();
        IPv6Client.Dispose();
    }
}
