using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RTSharp.Shared.Abstractions;
using Serilog;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using RTSharp.Core.Services.Cache.Images;
using System.Threading.Channels;
using RTSharp.Core;
using System.Net;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using ConcurrentCollections;
using Polly;
using Polly.Bulkhead;
using RTSharp.Core.Services.Cache.ASCache;
using Avalonia.Threading;
using Avalonia.Media;
using RTSharp.Shared.Abstractions.Client;

using PeerKey = (RTSharp.Models.Torrent Torrent, System.Net.IPEndPoint IPPort);

namespace RTSharp.ViewModels.TorrentListing
{
    public partial class TorrentListingViewModel
    {
        static AsyncBulkheadPolicy? PeerInfoFetchQueue;
        static int PeerInfoFetchQueueLimit;
        static readonly Lock PeerInfoFetchQueueLock = new();

        private async Task PeersTasks(Models.Torrent Torrent, CancellationToken SelectionChange)
        {
            var peerInfoFetches = Channel.CreateUnbounded<Models.Peer>(new UnboundedChannelOptions() {
                SingleReader = true,
                SingleWriter = true
            });
            var peersChanges = Channel.CreateUnbounded<(Models.Torrent, ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey>)>(new UnboundedChannelOptions() {
                SingleReader = true,
                SingleWriter = true
            });

            await Task.WhenAll(
                await Task.Factory.StartNew(() => PeerInfoFetch(peerInfoFetches), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default),
                await Task.Factory.StartNew(() => PeersModelUpdates(peersChanges, peerInfoFetches, SelectionChange), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.FromCurrentSynchronizationContext()),
                await Task.Factory.StartNew(() => GetPeersChanges(Torrent, peersChanges, SelectionChange), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default)
            );
        }

        private async Task PeerInfoFetch(Channel<Models.Peer> PeerInfoFetches)
        {
            AsyncBulkheadPolicy peerInfoFetchQueue;
            using (var scope = Core.ServiceProvider.CreateScope()) {
                var limit = scope.ServiceProvider.GetRequiredService<Config>().Caching.Value.ConcurrentPeerCachingRequests;

                lock (PeerInfoFetchQueueLock) {
                    if (PeerInfoFetchQueue == null || PeerInfoFetchQueueLimit != limit) {
                        PeerInfoFetchQueue = Policy.BulkheadAsync(limit);
                        PeerInfoFetchQueueLimit = limit;
                    }
                    peerInfoFetchQueue = PeerInfoFetchQueue;
                }
            }

            var fetchingPeers = new ConcurrentHashSet<IPAddress>();

            await foreach (var peer in PeerInfoFetches.Reader.ReadAllAsync()) {
                if (!fetchingPeers.Add(peer.IPPort.Address)) // could be different port
                    continue;

                _ = peerInfoFetchQueue.ExecuteAsync(async () => {
                    using var innerScope = Core.ServiceProvider.CreateScope();
                    var favicons = innerScope.ServiceProvider.GetRequiredService<Core.Services.Favicon>();
                    var config = innerScope.ServiceProvider.GetRequiredService<Config>();
                    var asCache = innerScope.ServiceProvider.GetRequiredService<ASCache>();
                    var imageCache = innerScope.ServiceProvider.GetRequiredService<ImageCache>();
                    var whoisProviders = innerScope.ServiceProvider.GetRequiredService<IEnumerable<IWhoisProvider>>();

                    try {
                        var asInfo = await asCache.GetCachedAS(peer.IPPort.Address);
                        if (asInfo != null) {
                            var cachedImage = await imageCache.GetCachedImage(asInfo.ImageHash);
                            var cachedOrigin = asInfo.Organization + (asInfo.Domain != null ? $" [{asInfo.Domain}]" : "");
                            Dispatcher.UIThread.Post(() => {
                                foreach (var x in PeersViewModel.Peers.Where(x => x.IPPort.Address.Equals(peer.IPPort.Address))) {
                                    x.Origin = cachedOrigin;
                                    x.Icon = cachedImage;
                                }
                            });
                            return;
                        }

                        var behavior = config.Behavior.Value;
                        var whoisProvider = whoisProviders.FirstOrDefault(x => x.Id == behavior.PeerOriginLookupMethod) ?? whoisProviders.FirstOrDefault();
                        WhoisInfo? whois = whoisProvider == null ? null : await whoisProvider.GetWhoisInfo(peer.IPPort.Address, behavior.PeerOriginReplacements ?? new());

                        if (whois == null) {
                            Dispatcher.UIThread.Post(() => {
                                foreach (var x in PeersViewModel.Peers.Where(x => x.IPPort.Address.Equals(peer.IPPort.Address))) {
                                    x.Icon = null;
                                    x.Origin = "Unknown";
                                }
                            }, DispatcherPriority.Default);
                            return;
                        }

                        (byte[] Hash, Bitmap Image)? realImage = null, flagImage = null;
                        IImage? peerIcon = null;

                        if (whois.Country != null) {
                            realImage = flagImage = await imageCache.AddImage(AssetLoader.Open(new Uri($"avares://RTSharp/Assets/Icons/Flags/{whois.Country.ToLowerInvariant()}.png")));
                            peerIcon = realImage!.Value.Image;
                        }

                        Dispatcher.UIThread.Post(() => {
                            foreach (var x in PeersViewModel.Peers.Where(x => x.IPPort.Address.Equals(peer.IPPort.Address))) {
                                x.Icon = peerIcon;
                                x.Origin = whois.Organization + (whois.Domain != null ? $" [{whois.Domain}]" : "");
                            }
                        }, DispatcherPriority.Default);

                        System.IO.Stream? favicon = null;
                        if (whois.Domain != null) {
                            favicon = await favicons.GetFavicon(whois.Domain);
                        }

                        if (favicon != null) {
                            realImage = await imageCache.AddImage(favicon);
                            if (realImage != null) {
                                peerIcon = realImage.Value.Image;

                                Dispatcher.UIThread.Post(() => {
                                    foreach (var x in PeersViewModel.Peers.Where(x => x.IPPort.Address.Equals(peer.IPPort.Address))) {
                                        x.Icon = peerIcon;
                                    }
                                }, DispatcherPriority.Default);
                            } else {
                                realImage = flagImage;
                            }
                        }

                        if (realImage != null) {
                            await asCache.AddCachedAS(whois.Range, new CachedAS(whois.Domain, whois.Organization, whois.Country, realImage.Value.Hash));
                        }
                    } finally {
                        fetchingPeers.TryRemove(peer.IPPort.Address);
                    }
                });
            }
        }

        private async Task PeersModelUpdates(Channel<(Models.Torrent, ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey>)> PeersChanges, Channel<Models.Peer> PeerInfoFetches, CancellationToken SelectionChange)
        {
            Models.Torrent? lastFetchedFor = null;

            try {
                PeersViewModel.Peers.Clear();

                await foreach (var (fetchedFor, peers) in PeersChanges.Reader.ReadAllAsync()) {
                    if (SelectionChange.IsCancellationRequested)
                        break;

                    if (lastFetchedFor == null || !fetchedFor.Hash.SequenceEqual(lastFetchedFor!.Hash) || fetchedFor.DataOwner != lastFetchedFor.DataOwner) {
                        PeersViewModel.Peers.Clear();
                    }

                    var hs = PeersViewModel.Peers.ToDictionary(x => (x.Torrent, x.IPPort), x => x);

                    // Remove
                    foreach (var removed in peers.Removed) {
                        if (hs.TryGetValue(removed, out var removePeer)) {
                            PeersViewModel.Peers.Remove(removePeer);
                        }
                    }

                    var added = new List<Models.Peer>();
                    foreach (var (torrent, changedPeer) in peers.FullUpdate) {
                        if (hs.TryGetValue((torrent, changedPeer.IPPort), out var peer)) {
                            // Update
                            peer.UpdateFromPluginModel(changedPeer);
                        } else {
                            // Add
                            peer = Models.Peer.FromPluginModel(torrent, changedPeer);
                            peer.Origin = "Loading...";
                            added.Add(peer);
                        }

                        if (peer.Origin == "Loading..." && (peer.DLSpeed > 0 || peer.UPSpeed > 0))
                            PeerInfoFetches.Writer.TryWrite(peer);
                    }

                    // Sort existing
                    PeersViewModel.SortPeers();
                    // Insert into correct places
                    PeersViewModel.InsertPeers(added);

                    lastFetchedFor = fetchedFor;
                }
            } catch (Exception ex) {
                Log.Logger.Fatal(ex, "PeersModelUpdates task has exited");
            } finally {
                PeerInfoFetches.Writer.Complete();
            }
        }

        private async Task GetPeersChanges(Models.Torrent current, Channel<(Models.Torrent, ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey>)> PeersChanges, CancellationToken SelectionChange)
        {
            try {
                Dictionary<PeerKey, Peer>? previousPeers = null;

                while (!SelectionChange.IsCancellationRequested) {
                    using var scope = Core.ServiceProvider.CreateScope();
                    var config = scope.ServiceProvider.GetRequiredService<Config>();

                    var delayTask = Task.Delay(config.Behavior.Value.PeersPollingInterval, SelectionChange);

                    List<(Models.Torrent Torrent, Peer Peer)> peers;
                    try {
                        peers = await FetchForMembers(current, (dataProvider, torrents) => dataProvider.GetPeers(torrents, SelectionChange));
                    } catch (Exception ex) {
                        Log.Logger.Error(ex, "Peer poll failed");
                        return;
                    }

                    ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey> changes;

                    if (previousPeers == null) {
                        previousPeers = peers.ToDictionary(x => (x.Torrent, x.Peer.IPPort), x => x.Peer);
                        changes = new ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey>(peers, [], Array.Empty<PeerKey>());
                    } else {
                        var changedPeers = new List<(Models.Torrent Torrent, Peer Peer)>();
                        var removedPeers = new List<PeerKey>();

                        foreach (var (torrent, newPeer) in peers) {
                            var foundInPrevious = previousPeers.TryGetValue((torrent, newPeer.IPPort), out var prevPeer);

                            if (foundInPrevious) {
                                previousPeers.Remove((torrent, newPeer.IPPort));

                                if (prevPeer!.Flags != newPeer.Flags ||
                                    prevPeer.Downloaded != newPeer.Downloaded ||
                                    prevPeer.Uploaded != newPeer.Uploaded ||
                                    prevPeer.DLSpeed != newPeer.DLSpeed ||
                                    prevPeer.UPSpeed != newPeer.UPSpeed ||
                                    prevPeer.PeerDLSpeed != newPeer.PeerDLSpeed) {
                                    // Changed
                                    changedPeers.Add((torrent, newPeer));
                                }
                            } else {
                                // New
                                changedPeers.Add((torrent, newPeer));
                            }
                        }

                        foreach (var (key, _) in previousPeers) {
                            // Removed
                            removedPeers.Add(key);
                        }

                        changes = new ListingChanges<(Models.Torrent Torrent, Peer Peer), Models.Peer, PeerKey>(changedPeers, [], removedPeers);
                        previousPeers = peers.ToDictionary(x => (x.Torrent, x.Peer.IPPort), x => x.Peer);
                    }

                    PeersChanges.Writer.TryWrite((current, changes));

                    await Task.WhenAny(delayTask); // doesn't throw
                }
            } catch (Exception ex) {
                Log.Logger.Fatal(ex, "GetPeersChanges task has died.");
            } finally {
                PeersChanges.Writer.Complete();
            }
        }
    }
}
