using Microsoft.AspNetCore.Server.Kestrel.Core;

using RTSharp.Daemon.Services;
using RTSharp.Daemon.Services.ForwardProxy;
using RTSharp.Daemon.Utils;

using System.Net;
using System.Runtime.InteropServices;

public static class Program
{
    public static volatile ReloadableServerCertificate ServerCertificate = null!; // set later
    public static volatile string[] AllowedClients = [];

    public static void Main(string[] args)
    {
        var daemonConfigPath = Paths.GetConfigPath();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            Args = args,
            ContentRootPath = daemonConfigPath
        });
        builder.Services.AddLogging(options =>
        {
            options.AddSimpleConsole(c =>
            {
                c.TimestampFormat = "[yyyy-MM-ddTHH:mm:ss.fffffffK] ";
                c.SingleLine = true;
                c.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Default;
                c.IncludeScopes = false;
                c.UseUtcTimestamp = false;
            });
        });

        builder.Services.AddGrpc(options => {
            options.Interceptors.Add<RTSharp.Daemon.GRPCServices.Interceptors.GrpcInterceptor>();
        });
        builder.Services.AddSingleton<RTSharp.Shared.Abstractions.ISpeedMovingAverageService, SpeedMovingAverageService>();
        builder.Services.AddSingleton<FileTransferService>();
        builder.Services.AddSingleton<SessionsService>();
        builder.Services.AddSingleton(services => {
            var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value;
            return new DaemonDatabase(Paths.ResolveStatePath(options.DatabasePath, builder.Environment.ContentRootPath, "rtsharp.db"));
        });
        builder.Services.AddSingleton<InstalledScriptsService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<InstalledScriptsService>());
        builder.Services.AddSingleton<ChannelsService>();
        builder.Services.AddSingleton<TorrentOpService>();
        builder.Services.AddSingleton<V1ToV2InfoHashCache>();
        builder.Services.AddSingleton<EventsService>();
        builder.Services.Configure<ServerOptions>(builder.Configuration);
        builder.Services.Configure<RTSharp.Daemon.Services.Prometheus.PrometheusOptions>(builder.Configuration.GetSection("Prometheus"));
        builder.Services.AddSingleton<RTSharp.Daemon.Services.Prometheus.PrometheusMetricsService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<RTSharp.Daemon.Services.Prometheus.PrometheusMetricsService>());

        builder.Services.Configure<TrackerProxyOptions>(builder.Configuration.GetSection("TrackerProxy"));
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton<TrackerProxyMetrics>();
        builder.Services.AddSingleton<TrackerDnsPreferences>();
        builder.Services.AddSingleton<InterceptedTransport>();
        builder.Services.AddSingleton<ForwardProxyService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ForwardProxyService>());

        foreach (var key in builder.Configuration.GetSection("DataProviders:rtorrent").GetChildren().Select(x => x.Key)) {
            builder.Services.Configure<RTSharp.Daemon.Services.rtorrent.ConfigModel>(key, builder.Configuration.GetSection("DataProviders:rtorrent:" + key));
    
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.TorrentPoll.TorrentPolling>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.SCGICommunication>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.RtorrentVersionService>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.Grpc>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.RTorrentOpService>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.SettingsService>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.rtorrent.RtorrentMonitor>(key);
            builder.Services.AddHostedService(services => services.GetRequiredKeyedService<RTSharp.Daemon.Services.rtorrent.RtorrentMonitor>(key));
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.TorrentPoll.TorrentPollingService>(key,
                (services, _) => services.GetRequiredKeyedService<RTSharp.Daemon.Services.rtorrent.TorrentPoll.TorrentPolling>(key));
            builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredKeyedService<RTSharp.Daemon.Services.rtorrent.TorrentPoll.TorrentPolling>(key));
    
            Console.WriteLine($"Registered data provider '{key}'");
    
            builder.Services.AddKeyedSingleton(key, (services, key) => new RTSharp.Daemon.GRPCServices.DataProvider.RegisteredDataProvider(services, RTSharp.Daemon.GRPCServices.DataProvider.DataProviderType.rtorrent, (string)key));
        }

        foreach (var key in builder.Configuration.GetSection("DataProviders:qbittorrent").GetChildren().Select(x => x.Key)) {
            builder.Services.Configure<RTSharp.Daemon.Services.qbittorrent.ConfigModel>(key, builder.Configuration.GetSection("DataProviders:qbittorrent:" + key));

            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.qbittorrent.Grpc>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.qbittorrent.TorrentPolling>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.TorrentPoll.TorrentPollingService>(key,
                (services, _) => services.GetRequiredKeyedService<RTSharp.Daemon.Services.qbittorrent.TorrentPolling>(key));
            builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredKeyedService<RTSharp.Daemon.Services.qbittorrent.TorrentPolling>(key));
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.qbittorrent.SettingsGrpc>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.qbittorrent.QbitClient>(key);

            Console.WriteLine($"Registered data provider '{key}'");

            builder.Services.AddKeyedSingleton(key, (services, key) => new RTSharp.Daemon.GRPCServices.DataProvider.RegisteredDataProvider(services, RTSharp.Daemon.GRPCServices.DataProvider.DataProviderType.qbittorrent, (string)key));
        }

        foreach (var key in builder.Configuration.GetSection("DataProviders:transmission").GetChildren().Select(x => x.Key)) {
            builder.Services.Configure<RTSharp.Daemon.Services.transmission.ConfigModel>(key, builder.Configuration.GetSection("DataProviders:transmission:" + key));

            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.transmission.Grpc>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.transmission.TorrentPolling>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.TorrentPoll.TorrentPollingService>(key,
                (services, _) => services.GetRequiredKeyedService<RTSharp.Daemon.Services.transmission.TorrentPolling>(key));
            builder.Services.AddSingleton<IHostedService>(services => services.GetRequiredKeyedService<RTSharp.Daemon.Services.transmission.TorrentPolling>(key));
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.transmission.SettingsGrpc>(key);
            builder.Services.AddKeyedSingleton<RTSharp.Daemon.Services.transmission.TransmissionClient>(key);

            Console.WriteLine($"Registered data provider '{key}'");

            builder.Services.AddKeyedSingleton(key, (services, key) => new RTSharp.Daemon.GRPCServices.DataProvider.RegisteredDataProvider(services, RTSharp.Daemon.GRPCServices.DataProvider.DataProviderType.transmission, (string)key));
        }

        builder.Services.AddSingleton<RTSharp.Daemon.GRPCServices.DataProvider.RegisteredDataProviders>();

        bool loadConfig()
        {
            AllowedClients = builder.Configuration.GetSection("AllowedClients").Get<string[]>() ?? [];

            var certs = builder.Configuration.GetCertificates();

            if (certs.Public == null || certs.Private == null) {
                Console.WriteLine("No server certificate configured.");
                return false;
            }

            var prev = ServerCertificate;
            ServerCertificate = new ReloadableServerCertificate(certs);
            if (!ServerCertificate.Load()) {
                ServerCertificate = prev;
                return false;
            }
            return true;
        }

        if (!loadConfig()) {
            Environment.Exit(1);
        }

        builder.WebHost.ConfigureKestrel(kestrelServerOptions => {
            kestrelServerOptions.Limits.Http2.InitialStreamWindowSize = 8 * 1024 * 1024;
            kestrelServerOptions.Limits.Http2.InitialConnectionWindowSize = 16 * 1024 * 1024;

            foreach (var address in builder.Configuration.GetListenAddresses()) {
                kestrelServerOptions.Listen(IPEndPoint.Parse(address), cfg => {
                    cfg.UseHttps(opts => {
                        opts.SslProtocols = System.Security.Authentication.SslProtocols.Tls13;
                        opts.ServerCertificateSelector = (ctx, sni) => ServerCertificate.Current;
                        opts.OnAuthenticate = (ctx, innerOpts) => {
                            var logger = kestrelServerOptions.ApplicationServices.GetRequiredService<ILogger<KestrelServer>>();
                            innerOpts.ClientCertificateRequired = true;
                            innerOpts.RemoteCertificateValidationCallback = (sender, certificate, chain, errors) => {
                                var logger = kestrelServerOptions.ApplicationServices.GetRequiredService<ILogger<KestrelServer>>();

                                if (certificate == null) {
                                    logger.LogWarning($"Client {ctx.RemoteEndPoint!.ToString()} disallowed (no certificate)");
                                    return false;
                                }

                                var clientThumbprint = certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);

                                if (AllowedClients.Length == 0 && false /* disable, allowing client depends on one button press which is not great */) {
                                    Console.WriteLine();
                                    Console.WriteLine("You have no allowed clients set up, but a client is attempting to connect to");
                                    Console.WriteLine("the server.");
                                    Console.WriteLine();
                                    Console.WriteLine("Client thumbprint: ");
                                    Console.WriteLine(clientThumbprint);
                                    Console.WriteLine();
                                    Console.Write("Allow client? [Y/N]: ");
                                    var key = Console.ReadKey();
                                    if (key.KeyChar != 'Y' && key.KeyChar != 'y')
                                        return false;

                                    return true;
                                }

                                if (AllowedClients.Any(x => x.Equals(clientThumbprint, StringComparison.OrdinalIgnoreCase))) {
                                    logger.LogInformation($"Client {ctx.RemoteEndPoint!.ToString()} (thumbprint {clientThumbprint}) connected");
                                    return true;
                                }
                        
                                logger.LogWarning($"Client {ctx.RemoteEndPoint!.ToString()} (thumbprint {clientThumbprint}) disallowed");
                                return false;
                            };
                        };
                        opts.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.NoCertificate;
                    });
                });
            }
        });

        var app = builder.Build();

        _ = app.Services.GetRequiredService<DaemonDatabase>();

        var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Program");

        AppDomain.CurrentDomain.UnhandledException += (sender, e) => {
            startupLogger.LogCritical(e.ExceptionObject as Exception, "Unhandled exception (terminating: {isTerminating})", e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (sender, e) => {
            startupLogger.LogError(e.Exception, "Unobserved task exception");
            e.SetObserved();
        };

        var forwardProxy = app.Services.GetRequiredService<ForwardProxyService>();

        PosixSignalRegistration.Create(PosixSignal.SIGHUP, context => {
            context.Cancel = true;
            forwardProxy.Reload();
            if (!loadConfig()) {
                Console.WriteLine("Failed to reload server configuration");
                return;
            }

            Console.WriteLine("Server configuration reloaded");
        });

        app.MapGrpcService<RTSharp.Daemon.GRPCServices.FilesService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.ServerService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.TorrentsService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.TorrentService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.StatsService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.LogsService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.RtorrentSettingsService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.QBittorrentSettingsService>();
        app.MapGrpcService<RTSharp.Daemon.GRPCServices.DataProvider.TransmissionSettingsService>();

        var prometheusOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RTSharp.Daemon.Services.Prometheus.PrometheusOptions>>().Value;
        if (prometheusOptions.Enabled) {
            app.MapGet(prometheusOptions.Path, (RTSharp.Daemon.Services.Prometheus.PrometheusMetricsService metrics) => Results.Text(metrics.Render(), "text/plain; charset=utf-8"));
        }

        app.Run();
    }

}
