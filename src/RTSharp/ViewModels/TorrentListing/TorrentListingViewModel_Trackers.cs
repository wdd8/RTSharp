using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RTSharp.Shared.Abstractions;
using System.Reactive.Linq;
using Serilog;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using RTSharp.Core.Services.Cache.Images;
using System.Threading.Channels;
using RTSharp.Shared.Utils;
using RTSharp.Core;
using RTSharp.Core.Services.Database.TrackerDb;
using Avalonia.Threading;
using Avalonia.Media;

namespace RTSharp.ViewModels.TorrentListing
{
    public partial class TorrentListingViewModel
    {
        private async Task TrackersTasks(Models.Torrent Torrent, CancellationToken SelectionChange)
        {
            var trackersChanges = Channel.CreateUnbounded<(Models.Torrent, IList<(Models.Torrent Torrent, Tracker Tracker)>)>(new UnboundedChannelOptions() {
                SingleReader = true,
                SingleWriter = true
            });
            var trackerInfoFetches = Channel.CreateUnbounded<Models.Tracker>(new UnboundedChannelOptions() {
                SingleReader = true,
                SingleWriter = true
            });

            await Task.WhenAll(
                await Task.Factory.StartNew(() => TrackerInfoFetch(trackerInfoFetches), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default),
                await Task.Factory.StartNew(() => TrackersModelUpdates(trackersChanges, trackerInfoFetches, SelectionChange), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.FromCurrentSynchronizationContext()),
                await Task.Factory.StartNew(() => GetTrackersChanges(Torrent, trackersChanges, SelectionChange), CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default)
            );
        }

        public static async Task UpdateTrackersInTorrents()
        {
            var resolved = new Dictionary<string, (bool Found, string? Name, IImage? Icon)>();
            var updates = new List<(Models.Torrent Torrent, string? Name, IImage? Icon)>();

            await Task.Run(async () => {
                using var scope = Core.ServiceProvider.CreateScope();
                var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();
                var imageCache = scope.ServiceProvider.GetRequiredService<ImageCache>();

                foreach (var torrent in Core.TorrentPolling.TorrentPolling.Torrents.GetSnapshot()) {
                    var domain = UriUtils.GetDomainForTracker(torrent.TrackerSingle);

                    if (!resolved.TryGetValue(domain, out var info)) {
                        var trackerInfo = trackerDb.GetTrackerInfo(domain);
                        IImage? icon = null;
                        if (trackerInfo?.ImageHash != null)
                            icon = await imageCache.GetCachedImage(trackerInfo.ImageHash);
                        info = (trackerInfo != null, trackerInfo?.Name, icon);
                        resolved[domain] = info;
                    }

                    if (!info.Found)
                        continue;

                    updates.Add((torrent, info.Name, info.Icon));
                }
            });

            if (updates.Count == 0)
                return;

            await Dispatcher.UIThread.InvokeAsync(() => {
                foreach (var (torrent, name, icon) in updates) {
                    torrent.TrackerDisplayName = name;
                    if (icon != null)
                        torrent.TrackerIcon = icon;
                }
            });
        }

        private async Task TrackersModelUpdates(Channel<(Models.Torrent, IList<(Models.Torrent Torrent, Tracker Tracker)>)> TrackersChanges, Channel<Models.Tracker> TrackerInfoFetches, CancellationToken SelectionChange)
        {
            Models.Torrent? lastFetchedFor = null;

            try {
                using var scope = Core.ServiceProvider.CreateScope();
                var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();

                TrackersViewModel.Trackers.Clear();

                await foreach (var (fetchedFor, trackers) in TrackersChanges.Reader.ReadAllAsync()) {
                    if (SelectionChange.IsCancellationRequested)
                        break;

                    if (lastFetchedFor == null || !fetchedFor.Hash.SequenceEqual(lastFetchedFor!.Hash) || fetchedFor.DataOwner != lastFetchedFor.DataOwner) {
                        TrackersViewModel.Trackers.Clear();
                    }

                    var @new = new HashSet<(Models.Torrent, string)>(trackers.Count);
                    foreach (var (torrent, newTracker) in trackers)
                        @new.Add((torrent, newTracker.Uri));

                    // Remove first
                    var list = TrackersViewModel.Trackers;
                    for (var x = list.Count - 1;x >= 0;x--) {
                        if (!@new.Contains((list[x].Torrent, list[x].Uri)))
                            list.RemoveAt(x);
                    }

                    var existing = list.ToDictionary(x => (x.Torrent, x.Uri));
                    var added = new List<Models.Tracker>();
                    foreach (var (torrent, newTracker) in trackers) {
                        if (existing.TryGetValue((torrent, newTracker.Uri), out var oldTracker)) {
                            // Update
                            oldTracker.UpdateFromPluginModel(newTracker);
                        } else {
                            // Add
                            var tracker = Models.Tracker.FromPluginModel(torrent, newTracker, trackerDb.GetTrackerInfo(UriUtils.GetDomainForTracker(newTracker.Uri))?.Name);
                            added.Add(tracker);
                            TrackerInfoFetches.Writer.TryWrite(tracker);
                        }
                    }

                    // Sort existing
                    TrackersViewModel.SortTrackers();
                    // Insert into correct places
                    TrackersViewModel.InsertTrackers(added);

                    lastFetchedFor = fetchedFor;
                }
            } catch (Exception ex) {
                Log.Logger.Fatal(ex, "TrackersModelUpdates task has exited");
            } finally {
                TrackerInfoFetches.Writer.Complete();
            }
        }

        private async Task TrackerInfoFetch(Channel<Models.Tracker> TrackerInfoFetches)
        {
            await foreach (var tracker in TrackerInfoFetches.Reader.ReadAllAsync()) {
                try {
                    using var scope = Core.ServiceProvider.CreateScope();
                    var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();
                    var imageCache = scope.ServiceProvider.GetRequiredService<ImageCache>();

                    var trackerInfo = trackerDb.GetTrackerInfo(tracker.Domain);

                    if (trackerInfo != null) {
                        var icon = trackerInfo.ImageHash == null ? null : await imageCache.GetCachedImage(trackerInfo.ImageHash);

                        Dispatcher.UIThread.Post(() => {
                            tracker.DisplayName = trackerInfo.Name;
                            tracker.UpdateDisplay();
                            tracker.Icon = icon;
                        });
                        continue;
                    }

                    var favicons = scope.ServiceProvider.GetRequiredService<Core.Services.Favicon>();
                    var domainParser = scope.ServiceProvider.GetRequiredService<Core.Services.DomainParser>();

                    System.IO.Stream? favicon = null;
                    var domain = UriUtils.GetDomainForTracker(tracker.Uri);
                    if (!string.IsNullOrEmpty(domain)) {
                        var domainInfo = domainParser.Parse(domain);
                        if (domainInfo?.RegistrableDomain != null)
                            favicon = await favicons.GetFavicon(domainInfo.RegistrableDomain);
                    }

                    byte[]? hash = null;
                    if (favicon != null) {
                        var img = await imageCache.AddImage(favicon);
                        if (img != null) {
                            hash = img.Value.Hash;
                            var icon = img.Value.Image;
                            Dispatcher.UIThread.Post(() => tracker.Icon = icon);
                        }
                    }

                    await trackerDb.AddOrUpdateTrackerInfo(tracker.Domain, new TrackerInfo(tracker.Domain, tracker.Domain, hash));
                    await UpdateTrackersInTorrents();
                } catch (Exception ex) {
                    Log.Logger.Warning(ex, "Failed to resolve tracker info for {Uri}", tracker.Uri);
                }
            }
        }

        private async Task GetTrackersChanges(Models.Torrent current, Channel<(Models.Torrent, IList<(Models.Torrent Torrent, Tracker Tracker)>)> TrackersChanges, CancellationToken SelectionChange)
        {
            try {
                while (!SelectionChange.IsCancellationRequested) {
                    using var scope = Core.ServiceProvider.CreateScope();
                    var config = scope.ServiceProvider.GetRequiredService<Config>();

                    var delayTask = Task.Delay(config.Behavior.Value.TrackersPollingInterval, SelectionChange);

                    List<(Models.Torrent Torrent, Tracker Tracker)> trackers;
                    try {
                        trackers = await FetchForMembers(current, (dataProvider, torrents) => dataProvider.GetTrackers(torrents, SelectionChange));
                    } catch (Exception ex) {
                        Log.Logger.Error(ex, "Trackers pool error");
                        return;
                    }

                    TrackersChanges.Writer.TryWrite((current, trackers));

                    await Task.WhenAny(delayTask);
                }
            } catch (Exception ex) {
                Log.Logger.Fatal(ex, "GetTrackersChanges task has died.");
                throw;
            } finally {
                TrackersChanges.Writer.Complete();
            }
        }
    }
}
