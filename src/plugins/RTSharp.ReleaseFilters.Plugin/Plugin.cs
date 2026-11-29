using RTSharp.Shared.Abstractions;
using RTSharp.Shared.Abstractions.Client;
using RTSharp.Shared.Utils;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

using ReleaseName = RTSharp.Shared.Utils.ReleaseNameParser.ReleaseName;

namespace RTSharp.ReleaseFilters.Plugin;

public class Plugin : BasePlugin<PluginConfigContainer<PluginInstanceConfig>>
{
    public override string Name => "Release filters";

    public override string Description => "Filters torrents by parts of their release name, such as res:1080p, in the filter box";

    public override string Author => "RTSharp";

    public override int CompatibleMajorVersion => 0;

    public override Guid GUID { get; } = new Guid("2EAC7D50-01D9-4666-9872-F8FF70DB7F19");

    public override PluginCapabilities Capabilities => new PluginCapabilities(
        HasSettingsWindow: false
    );

    /// <summary>
    /// Release name to parsed obj cache
    /// </summary>
    private readonly ConditionalWeakTable<string, ReleaseName> Releases = new();

    /// <summary>
    /// Names a filter has sent to <see cref="Unparsed"/>, so each goes once
    /// </summary>
    private readonly ConditionalWeakTable<string, object?> Queued = new();
    private readonly Channel<string> Unparsed = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    private readonly CancellationTokenSource Cts = new();
    private Task ParsingTask = Task.CompletedTask;

    private readonly List<IDisposable> hFilters = [];

    public override Task Init(IPluginHost<PluginConfigContainer<PluginInstanceConfig>> Host, Action<(string Status, float Percentage)> Progress)
    {
        static Func<string, Func<ReleaseName, bool>> text(Func<ReleaseName, string> get) =>
            value => release => get(release).Equals(value, StringComparison.OrdinalIgnoreCase);

        static Func<string, Func<ReleaseName, bool>> list(Func<ReleaseName, string[]> get) =>
            value => release => {
                foreach (var item in get(release)) {
                    if (item.Equals(value, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            };

        static Func<string, Func<ReleaseName, bool>> number(Func<ReleaseName, int> get) =>
            value => Int32.TryParse(value, CultureInfo.InvariantCulture, out var n) ? release => get(release) == n : _ => false;

        static Func<string, Func<ReleaseName, bool>> flag(Func<ReleaseName, bool> get) =>
            value => Boolean.TryParse(value, out var b) ? release => get(release) == b : _ => false;

        void register(string key, Func<string, Func<ReleaseName, bool>> createMatch) =>
            hFilters.Add(Host.RegisterTorrentListingFilter(key, value => {
                var match = createMatch(value);
                return torrent => {
                    if (Releases.TryGetValue(torrent.Name, out var release))
                        return match(release);

                    // Filters run on the UI thread, so the name is parsed off it and the listing filtered again once it is
                    if (Queued.TryAdd(torrent.Name, null))
                        Unparsed.Writer.TryWrite(torrent.Name);
                    return false;
                };
            }));

        register("type", text(x => x.Type));
        register("artist", text(x => x.Artist));
        register("title", text(x => x.Title));
        register("subtitle", text(x => x.Subtitle));
        register("alt", text(x => x.Alt));
        register("platform", text(x => x.Platform));
        register("arch", text(x => x.Arch));
        register("source", text(x => x.Source));
        register("res", text(x => x.Resolution));
        register("collection", text(x => x.Collection));
        register("year", number(x => x.Year));
        register("month", number(x => x.Month));
        register("day", number(x => x.Day));
        register("series", number(x => x.Series));
        register("episode", number(x => x.Episode));
        register("version", text(x => x.Version));
        register("disc", text(x => x.Disc));
        register("codec", list(x => x.Codec));
        register("hdr", list(x => x.HDR));
        register("bitdepth", text(x => x.BitDepth));
        register("audio", list(x => x.Audio));
        register("channels", text(x => x.Channels));
        register("other", list(x => x.Other));
        register("cut", list(x => x.Cut));
        register("edition", list(x => x.Edition));
        register("language", list(x => x.Language));
        register("size", text(x => x.Size));
        register("region", text(x => x.Region));
        register("container", text(x => x.Container));
        register("genre", text(x => x.Genre));
        register("id", text(x => x.ID));
        register("group", text(x => x.Group));
        register("meta", list(x => x.Meta));
        register("site", text(x => x.Site));
        register("sum", text(x => x.Sum));
        register("pass", text(x => x.Pass));
        register("req", flag(x => x.Req));
        register("ext", text(x => x.Ext));

        ParsingTask = Task.Run(() => ParseNames(Host, Cts.Token));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Parses the names filters ask for, and filters the listing again after each run of names that were waiting together
    /// </summary>
    private async Task ParseNames(IPluginHost Host, CancellationToken CancellationToken)
    {
        var reader = Unparsed.Reader;
        try {
            while (await reader.WaitToReadAsync(CancellationToken)) {
                while (reader.TryRead(out var name))
                    Releases.AddOrUpdate(name, await ReleaseNameParser.Parse(name, CancellationToken));

                Host.RefreshTorrentListingFilter();
            }
        } catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested) {
        } catch (Exception ex) {
            // Such as the rls helper missing, which every name after would fail on too. The filters then match nothing
            Host.Logger.Error(ex, "Parsing release names failed, release filters stopped");
        }
    }

    public override async Task Unload()
    {
        foreach (var filter in hFilters)
            filter.Dispose();

        Cts.Cancel();
        await ParsingTask;
    }
}
