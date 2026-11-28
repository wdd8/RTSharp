using Microsoft.Extensions.Options;
using QBittorrent.Client;
using RTSharp.Daemon.Exceptions;
using RTSharp.Daemon.Services.ForwardProxy;
using RTSharp.Daemon.Utils;
using System.Threading;

namespace RTSharp.Daemon.Services.qbittorrent;

public class QbitClient
{
    ConfigModel Config;
    private readonly string InstanceKey;
    private readonly ForwardProxyService Proxy;
    private readonly ILogger<QbitClient> Logger;

    public string Uri => Config.Uri;

    public QbitClient(IOptionsFactory<ConfigModel> Opts, [ServiceKey] string InstanceKey, ForwardProxyService Proxy, ILogger<QbitClient> Logger)
    {
        Config = Opts.Create(InstanceKey);
        this.InstanceKey = InstanceKey;
        this.Proxy = Proxy;
        this.Logger = Logger;
    }

    private volatile QBittorrentClient? Client;
    private long CreatedTicks = DateTime.MinValue.Ticks;

    public async Task<IQBittorrentClient2> Init()
    {
        if (Client == null || (String.IsNullOrEmpty(Config.ApiKey) && DateTime.UtcNow - new DateTime(Interlocked.Read(ref CreatedTicks), DateTimeKind.Utc) > TimeSpan.FromMinutes(30))) {
            try {
                var uri = new Uri(Config.Uri);

                Client = new QBittorrentClient(uri, ApiLevel.Auto);

                if (!String.IsNullOrEmpty(Config.ApiKey)) {
                    Client.SetApiKey(Config.ApiKey);
                } else if (!String.IsNullOrEmpty(Config.Username)) {
                    await Client.LoginAsync(Config.Username, Config.Password);
                } else {
                    throw new InvalidOperationException("qbittorrent data provider requires either ApiKey or Username/Password to be configured");
                }

                Interlocked.Exchange(ref CreatedTicks, DateTime.UtcNow.Ticks);
                return Client;
            } catch (Exception ex) {
                Client = null;
                Interlocked.Exchange(ref CreatedTicks, DateTime.MinValue.Ticks);

                if (ex.IsConnectionFailure())
                    throw new DataProviderFailure(ex.Message, ex, Config.Uri);

                throw;
            }
        }

        return Client;
    }

    public Task OnDaemonRestart(IQBittorrentClient2 Qbit, CancellationToken CancellationToken) => UpdateTrackerProxy(Qbit, CancellationToken);

    private async Task UpdateTrackerProxy(IQBittorrentClient2 Qbit, CancellationToken CancellationToken)
    {
        if (Config.TrackerProxy && Proxy.Port == null) {
            Logger.LogError("TrackerProxy is enabled for {Instance}, but we have no tracker proxy listener", InstanceKey);
            return;
        }

        try {
            var p = await Qbit.GetPreferencesAsync(CancellationToken);

            // Before API v2.9 "none" is -1 or 0, and the type has auth
            var hasProxy = p.ProxyType is { } type && type != ProxyType.None && (int)type != 0;
            var isOurs = p.ProxyUsername == ForwardProxyService.Username;

            if (!Config.TrackerProxy) {
                if (!hasProxy || !isOurs)
                    return;

                await Qbit.SetPreferencesAsync(new Preferences {
                    ProxyType = ProxyType.None,
                    ProxyAddress = "",
                    ProxyAuthenticationEnabled = false,
                    ProxyUsername = "",
                    ProxyPassword = ""
                }, CancellationToken);

                Logger.LogInformation("{Instance}: Unset tracker proxy", InstanceKey);
                return;
            }

            if (hasProxy && !isOurs) {
                Logger.LogWarning("{Instance} is set to foreign proxy {Address}:{Port}, tracker proxy not possible", InstanceKey, p.ProxyAddress, p.ProxyPort);
                return;
            }

            // Before API v2.9 the type is Socks5Auth instead of Socks5 with authentication enabled
            if ((p.ProxyType == ProxyType.Socks5 && p.ProxyAuthenticationEnabled == true || p.ProxyType == ProxyType.Socks5Auth) &&
                p.ProxyAddress == Config.TrackerProxyHost && p.ProxyPort == Proxy.Port && p.ProxyPassword == Proxy.Password && p.ProxyHostnameLookup == true &&
                p.ProxyBittorrent == true && p.ProxyPeerConnections == false && p.ProxyRss == false && p.ProxyMisc == false)
                return;

            await Qbit.SetPreferencesAsync(new Preferences {
                ProxyType = ProxyType.Socks5,
                ProxyAddress = Config.TrackerProxyHost,
                ProxyPort = Proxy.Port,
                ProxyAuthenticationEnabled = true,
                ProxyUsername = ForwardProxyService.Username,
                ProxyPassword = Proxy.Password,
                ProxyHostnameLookup = true,
                ProxyBittorrent = true,
                ProxyPeerConnections = false,
                ProxyRss = false,
                ProxyMisc = false
            }, CancellationToken);

            Logger.LogInformation("{Instance}: Set tracker proxy", InstanceKey);
        } catch (Exception ex) when (!CancellationToken.IsCancellationRequested) {
            Logger.LogError(ex, "{Instance}: Failed set proxy", InstanceKey);
        }
    }
}
