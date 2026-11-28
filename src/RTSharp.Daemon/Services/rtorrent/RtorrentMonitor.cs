using BencodeNET.Objects;
using BencodeNET.Parsing;

using Microsoft.Extensions.Options;

using RTSharp.Daemon.Services.ForwardProxy;
using RTSharp.Shared.Utils;

using System.Diagnostics;
using System.Security;

namespace RTSharp.Daemon.Services.rtorrent
{
    public class RtorrentMonitor : BackgroundService
    {
        private readonly IServiceScopeFactory ScopeFactory;
        private readonly V1ToV2InfoHashCache Cache;
        private readonly ILogger<RtorrentMonitor> Logger;
        private readonly string InstanceKey;
        private readonly ConfigModel Config;

        public RtorrentMonitor(IServiceScopeFactory ScopeFactory, [ServiceKey] string InstanceKey, V1ToV2InfoHashCache Cache, IOptionsFactory<ConfigModel> Opts, ILogger<RtorrentMonitor> Logger)
        {
            this.InstanceKey = InstanceKey;
            this.ScopeFactory = ScopeFactory;
            this.Cache = Cache;
            this.Config = Opts.Create(InstanceKey);
            this.Logger = Logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested) {
                using var scope = ScopeFactory.CreateScope();
                var scgi = scope.ServiceProvider.GetRequiredKeyedService<SCGICommunication>(InstanceKey);
                var version = scope.ServiceProvider.GetRequiredKeyedService<RtorrentVersionService>(InstanceKey);

                version.Invalidate();

                SCGICommunication.ScgiResponse pidResponse;
                try {
                    pidResponse = await scgi.Get("<?xml version=\"1.0\"?><methodCall><methodName>system.pid</methodName><params></params></methodCall>", stoppingToken);
                } catch {
                    await Task.Delay(1000, stoppingToken);
                    continue;
                }

                long pid;
                using (pidResponse) {
                    var result = pidResponse.Reader();
                    XMLUtils.SeekTo(ref result, XMLUtils.METHOD_RESPONSE);
                    XMLUtils.SeekFixed(ref result, XMLUtils.SINGLE_PARAM);
                    pid = XMLUtils.GetValue<long>(ref result);
                }

                Process proc;
                try {
                    proc = Process.GetProcessById((int)pid);
                } catch (Exception ex) {
                    await Task.Delay(10000, stoppingToken);
                    Logger.LogError(ex, "Failed to get process by pid provided by rtorrent");
                    continue;
                }

                Logger.LogTrace("Rtorrent: " + pid);

                using var response = await scgi.Get("<?xml version=\"1.0\" ?><methodCall><methodName>system.multicall</methodName><params><param><value><array><data><value><struct><member><name>methodName</name><value><string>method.set_key</string></value></member><member><name>params</name><value><array><data><value><string></string></value><value><string>event.download.finished</string></value><value><string>seedingtimertsharp</string></value><value><string>d.custom.set=seedingtime,\"$execute.capture={date,+%s}\"</string></value></data></array></value></member></struct></value><value><struct><member><name>methodName</name><value><string>method.set_key</string></value></member><member><name>params</name><value><array><data><value><string></string></value><value><string>event.download.inserted_new</string></value><value><string>addtimertsharp</string></value><value><string>d.custom.set=addtime,\"$execute.capture={date,+%s}\"</string></value></data></array></value></member></struct></value><value><struct><member><name>methodName</name><value><string>network.xmlrpc.size_limit.set</string></value></member><member><name>params</name><value><array><data><value><string></string></value><value><i8>67108863</i8></value></data></array></value></member></struct></value></data></array></value></param></params></methodCall>", stoppingToken);

                var responseStr = XMLUtils.GetUtf8String(response.Body);
                if (responseStr.Contains("faultCode", StringComparison.Ordinal)) {
                    Logger.LogError($"Rtorrent triggers: {responseStr}");
                    Logger.LogError("Torrent add/finish times may be unavailable");
                } else {
                    Logger.LogInformation("Rtorrent triggers set");
                }

                try {
                    await UpdateTrackerProxy(scgi, scope, await version.IsV16(stoppingToken), stoppingToken);
                } catch (Exception ex) when (!stoppingToken.IsCancellationRequested) {
                    Logger.LogError(ex, "Failed to update the tracker proxy of rtorrent {Instance}", InstanceKey);
                }

                try {
                    await PopulateInfoHashCache(scgi, scope, await version.IsV16(stoppingToken), stoppingToken);
                } catch (Exception ex) {
                    Logger.LogWarning(ex, "Failed to populate infohash cache");
                }

                try {
                    await proc.WaitForExitAsync(stoppingToken);
                } catch (TaskCanceledException) { }
            }
        }

        /// <summary>
        /// Points rtorrent to the tracker proxy when <see cref="ConfigModel.TrackerProxy"/> is set, otherwise removes the tracker proxy from rtorrent
        /// </summary>
        private async Task UpdateTrackerProxy(SCGICommunication Scgi, IServiceScope Scope, bool IsV16, CancellationToken StoppingToken)
        {
            var proxy = Scope.ServiceProvider.GetRequiredService<ForwardProxyService>();
            var proxySetting = IsV16 ? "network.proxy.http" : "network.http.proxy_address";

            var settings = Scope.ServiceProvider.GetRequiredKeyedService<SettingsService>(InstanceKey);
            var current = await settings.GetSettings(
                new SettingsService.SettingSpec(proxySetting, SCGI_DATA_TYPE.STRING, "Proxy"),
                new SettingsService.SettingSpec("network.http.cacert", SCGI_DATA_TYPE.STRING, "CaCert"));
            var url = current.GetValueOrDefault("Proxy") as string ?? "";
            var isOurs = ForwardProxyService.IsOwnProxyUrl(url);

            string set(string Method, string Value) =>
                "<value><struct><member><name>methodName</name><value><string>" + Method + "</string></value></member><member><name>params</name><value><array><data><value><string></string></value><value><string>" + SecurityElement.Escape(Value) + "</string></value></data></array></value></member></struct></value>";

            string calls;
            if (Config.TrackerProxy) {
                if (proxy.Port == null) {
                    Logger.LogError("TrackerProxy is enabled for {Instance}, but we have no tracker proxy listener", InstanceKey);
                    return;
                }

                if (url.Length != 0 && !isOurs) {
                    Logger.LogWarning("rtorrent {Instance} is set to foreign proxy {url}, tracker proxy not possible", InstanceKey, url);
                    return;
                }

                calls = set("network.http.cacert.set", proxy.BundlePath) + set(proxySetting + ".set", proxy.GetProxyUrl(Config.TrackerProxyHost));
            } else {
                if (!isOurs)
                    return;

                // rtorrent 0.16 rejects an empty HTTP proxy
                if (IsV16) {
                    Logger.LogWarning("rtorrent {Instance} is set to use tracker proxy, however it is disabled. Restart rtorrent to unbind proxy", InstanceKey);
                    return;
                }

                calls = set(proxySetting + ".set", "");
                if (current.GetValueOrDefault("CaCert") as string == proxy.BundlePath)
                    calls += set("network.http.cacert.set", "");
            }

            using var response = await Scgi.Get("<?xml version=\"1.0\"?><methodCall><methodName>system.multicall</methodName><params><param><value><array><data>" +
                calls +
                "</data></array></value></param></params></methodCall>", StoppingToken);

            var responseStr = XMLUtils.GetUtf8String(response.Body);
            if (responseStr.Contains("faultCode", StringComparison.Ordinal))
                Logger.LogError("{Instance}: Failed to set proxy {Response}", InstanceKey, responseStr);
            else if (Config.TrackerProxy)
                Logger.LogInformation("rtorrent {Instance}: Set tracker proxy", InstanceKey);
            else
                Logger.LogInformation("rtorrent {Instance}: Unset tracker proxy", InstanceKey);
        }

        private async Task PopulateInfoHashCache(SCGICommunication Scgi, IServiceScope Scope, bool IsV16, CancellationToken StoppingToken)
        {
            var multicall = IsV16 ? "d.multicall" : "d.multicall2";

            var total = 0;
            var candidates = new List<byte[]>();
            using (var response = await Scgi.Get("<?xml version=\"1.0\" ?><methodCall><methodName>" + multicall + "</methodName><params><param><value><string></string></value></param><param><value><string>main</string></value></param><param><value><string>d.hash=</string></value></param><param><value><string>d.is_meta=</string></value></param></params></methodCall>", StoppingToken)) {
                var result = response.Reader();
                XMLUtils.SeekTo(ref result, XMLUtils.METHOD_RESPONSE);
                XMLUtils.SeekFixed(ref result, XMLUtils.MULTICALL_START);

                while (!XMLUtils.CheckFor(result, XMLUtils.DATA_TOKEN_END)) {
                    XMLUtils.SeekFixed(ref result, XMLUtils.MULTICALL_RESPONSE_ENTRY_START);
                    var hashRaw = XMLUtils.GetValue<string>(ref result);
                    var isMeta = XMLUtils.GetValue<bool>(ref result);
                    XMLUtils.SeekFixed(ref result, XMLUtils.MULTICALL_RESPONSE_ENTRY_END);
                    total++;
                    if (!isMeta)
                        candidates.Add(Convert.FromHexString(hashRaw));
                }
            }

            var unknown = candidates.Where(v1 => !Cache.Contains(v1)).ToList();
            if (unknown.Count == 0)
                return;

            var op = Scope.ServiceProvider.GetRequiredKeyedService<RTorrentOpService>(InstanceKey);
            var paths = await op.GetDotTorrentFilePaths(unknown);

            var parser = new BencodeParser();
            int added = 0, failed = 0;
            foreach (var v1 in unknown) {
                try {
                    var bytes = await File.ReadAllBytesAsync(paths[v1], StoppingToken);
                    using var ms = new MemoryStream(bytes);
                    var dict = parser.Parse<BDictionary>(ms);
                    var (_, v2) = BencodeUtils.GetInfoHashes(dict);
                    Cache.Add(v1, v2);
                    added++;
                } catch (Exception ex) {
                    failed++;
                    Logger.LogTrace(ex, "Failed to read session .torrent for {Hash}", Convert.ToHexString(v1));
                }
            }

            Logger.LogDebug("Infohash cache populated: {Added} added, {Failed} failed, {Total} total", added, failed, total);
        }
    }
}
