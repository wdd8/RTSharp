using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// The proxy CA, the certificates it issues for intercepted hosts, and the CA bundle the torrent clients trust.
/// The CA and the bundle follow changes of their files at runtime.
/// </summary>
public sealed class ForwardProxyCertificates : IDisposable
{
    private const string CaFile = "ca.pem";
    private const string CaKeyFile = "ca.key";
    private const string BundleDirectory = "bundle";
    private const string BundleFile = "ca-bundle.pem";
    private static readonly TimeSpan LeafValidity = TimeSpan.FromDays(30);

    private sealed record Snapshot(X509Certificate2 Ca, ConcurrentDictionary<string, X509Certificate2> Leafs);

    private readonly string Directory;
    private readonly string SystemCaBundle;
    private readonly ILogger Logger;
    private readonly Lock Lock = new();
    private readonly ECDsa LeafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly List<FileSystemWatcher> Watchers = [];
    private readonly Timer ReloadDebounce;
    private volatile Snapshot? Current;

    public string BundlePath => Path.Combine(Directory, BundleDirectory, BundleFile);

    public ForwardProxyCertificates(string Directory, string SystemCaBundle, ILogger Logger)
    {
        this.Directory = Directory;
        this.SystemCaBundle = SystemCaBundle;
        this.Logger = Logger;
        ReloadDebounce = new Timer(_ => Reload());
    }

    public void Start()
    {
        System.IO.Directory.CreateDirectory(Path.Combine(Directory, BundleDirectory));
        Reload();

        if (Current == null)
            throw new InvalidOperationException($"Failed to load the tracker proxy CA from {Directory}");

        Watch(Directory, "*", Name => Name is CaFile or CaKeyFile);

        var systemDirectory = Path.GetDirectoryName(SystemCaBundle);
        if (systemDirectory != null && System.IO.Directory.Exists(systemDirectory))
            Watch(systemDirectory, Path.GetFileName(SystemCaBundle), _ => true);

        void Watch(string Path, string Filter, Func<string?, bool> Relevant)
        {
            var watcher = new FileSystemWatcher(Path, Filter) {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            FileSystemEventHandler changed = (_, e) => {
                if (Relevant(e.Name))
                    ReloadDebounce.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            };
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Renamed += (_, e) => {
                if (Relevant(e.Name))
                    ReloadDebounce.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
            };
            watcher.EnableRaisingEvents = true;
            Watchers.Add(watcher);
        }
    }

    /// <summary>
    /// Reloads the CA, dropping the issued certificates if it changed, and rebuilds the bundle
    /// </summary>
    public void Reload()
    {
        lock (Lock) {
            var ca = LoadOrCreateCa();
            if (ca == null) {
                if (Current != null)
                    Logger.LogError("Keeping the previous tracker proxy CA");
                return;
            }

            if (Current?.Ca.Thumbprint != ca.Thumbprint) {
                if (Current != null)
                    Logger.LogInformation("Tracker proxy CA changed to {Thumbprint}", ca.Thumbprint);
                Current = new Snapshot(ca, new ConcurrentDictionary<string, X509Certificate2>(StringComparer.OrdinalIgnoreCase));
            } else {
                ca.Dispose();
            }

            RebuildBundle(Current.Ca);
        }
    }

    /// <summary>
    /// Certificate presented to a client that sent a CONNECT to <paramref name="Host"/>
    /// </summary>
    public X509Certificate2 GetHostCertificate(string Host)
    {
        var snapshot = Current ?? throw new InvalidOperationException("Tracker proxy CA is not loaded");

        if (snapshot.Leafs.TryGetValue(Host, out var cached) && cached.NotAfter > DateTime.Now.AddDays(1))
            return cached;

        var leaf = IssueLeaf(snapshot.Ca, Host);
        snapshot.Leafs[Host] = leaf;
        return leaf;
    }

    private X509Certificate2 IssueLeaf(X509Certificate2 Ca, string Host)
    {
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(Host);

        var req = new CertificateRequest(subject.Build(), LeafKey, HashAlgorithmName.SHA256);

        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(Host, out var ip))
            san.AddIpAddress(ip);
        else
            san.AddDnsName(Host);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Ca, true, false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;

        var now = DateTimeOffset.UtcNow;
        var notAfter = now + LeafValidity;
        if (notAfter > Ca.NotAfter)
            notAfter = Ca.NotAfter;

        using var cert = req.Create(Ca, now.AddHours(-1), notAfter, serial);
        using var withKey = cert.CopyWithPrivateKey(LeafKey);
        // SslStream on Windows can't use ephemeral keys
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    private X509Certificate2? LoadOrCreateCa()
    {
        var certPath = Path.Combine(Directory, CaFile);
        var keyPath = Path.Combine(Directory, CaKeyFile);

        try {
            if (!File.Exists(certPath) && !File.Exists(keyPath)) {
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var req = new CertificateRequest("CN=RTSharp Tracker Proxy CA", key, HashAlgorithmName.SHA256);
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

                using var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

                WriteFile(keyPath, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                WriteFile(certPath, Encoding.ASCII.GetBytes(created.ExportCertificatePem()), null);

                Logger.LogInformation("Created tracker proxy CA {Thumbprint} in {Directory}", created.Thumbprint, Directory);
            }

            return X509Certificate2.CreateFromPem(File.ReadAllText(certPath), File.ReadAllText(keyPath));
        } catch (Exception ex) {
            Logger.LogError(ex, "Failed to load the tracker proxy CA from {Cert} and {Key}", certPath, keyPath);
            return null;
        }
    }

    private void RebuildBundle(X509Certificate2 Ca)
    {
        byte[] system;
        try {
            system = File.ReadAllBytes(SystemCaBundle);
        } catch (Exception ex) {
            Logger.LogWarning(ex, "Failed to read the system CA bundle {Path}, the tracker proxy CA bundle only trusts the proxy CA", SystemCaBundle);
            system = [];
        }

        var bundle = new MemoryStream();
        bundle.Write(system);
        if (system.Length != 0 && system[^1] != '\n')
            bundle.WriteByte((byte)'\n');
        bundle.Write(Encoding.ASCII.GetBytes(Ca.ExportCertificatePem()));
        bundle.WriteByte((byte)'\n');

        try {
            if (File.Exists(BundlePath) && File.ReadAllBytes(BundlePath).AsSpan().SequenceEqual(bundle.GetBuffer().AsSpan(0, (int)bundle.Length)))
                return;

            WriteFile(BundlePath, bundle.ToArray(), null);
            Logger.LogInformation("Tracker proxy CA bundle written to {Path}", BundlePath);
        } catch (Exception ex) {
            Logger.LogError(ex, "Failed to write the tracker proxy CA bundle {Path}", BundlePath);
        }
    }

    private static void WriteFile(string Path, byte[] Content, UnixFileMode? Mode)
    {
        var temp = Path + ".tmp";
        using (var fs = new FileStream(temp, new FileStreamOptions {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : Mode
        })) {
            fs.Write(Content);
        }
        File.Move(temp, Path, overwrite: true);
    }

    public void Dispose()
    {
        foreach (var watcher in Watchers)
            watcher.Dispose();
        ReloadDebounce.Dispose();
        LeafKey.Dispose();
    }
}
