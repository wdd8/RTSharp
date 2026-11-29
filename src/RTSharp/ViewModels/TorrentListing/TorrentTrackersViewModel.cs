using Avalonia.Collections;
using Avalonia.Controls;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using Microsoft.Extensions.DependencyInjection;

using RTSharp.Core.Services.Cache.Images;
using RTSharp.Core.Services.Database.TrackerDb;
using RTSharp.Shared.Abstractions;
using RTSharp.Shared.Utils;

using Serilog;

using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace RTSharp.ViewModels.TorrentListing
{
    public partial class TorrentTrackersViewModel : ObservableObject
    {
        public ObservableCollection<Models.Tracker> Trackers { get; } = new();
        public DataGridCollectionView TrackersView { get; }
        public ComparerSortingAdapterFactory SortingAdapterFactory { get; }
        private IComparer<object>? SortComparer;

        public Func<Window, Task<string?>> BrowseForIconDialog { get; set; } = null!; // view set

        public TorrentListingViewModel Parent { get; init; }

        [ObservableProperty]
        public partial Models.Torrent? Torrent { get; set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasSelectedItem))]
        public partial Models.Tracker? SelectedItem { get; set; }

        public bool HasSelectedItem => SelectedItem != null;

        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Models.Tracker))]
        [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Accesses Tracker")]
        public TorrentTrackersViewModel(TorrentListingViewModel Parent)
        {
            this.Parent = Parent;
            TrackersView = new DataGridCollectionView(Trackers);
            SortingAdapterFactory = new ComparerSortingAdapterFactory(comparer => {
                SortComparer = comparer;
                SortTrackers();
            });
        }

        public void SortTrackers()
        {
            if (SortComparer != null)
                Trackers.Sort(SortComparer);
        }

        public void InsertTrackers(List<Models.Tracker> New)
        {
            if (SortComparer != null) {
                Trackers.InsertSorted(CollectionsMarshal.AsSpan(New), SortComparer);
            } else {
                foreach (var tracker in New)
                    Trackers.Add(tracker);
            }
        }

        static readonly FrozenDictionary<string, Func<DataProviderTrackerCapabilities, bool>> StrToCap = new Dictionary<string, Func<DataProviderTrackerCapabilities, bool>>() {
            { "Add new tracker", x => x.AddNewTracker },
            { "Enable", x => x.EnableTracker },
            { "Disable", x => x.DisableTracker },
            { "Remove", x => x.RemoveTracker },
            { "Reannounce", x => x.ReannounceTracker },
            { "Replace", x => x.ReplaceTracker }
        }.ToFrozenDictionary();

        bool CanExecuteAction(string Action)
        {
            Debug.Assert(StrToCap.ContainsKey(Action));

            if (SelectedItem == null)
                return false;

            return StrToCap[Action](SelectedItem.Torrent.DataOwner.Instance.Tracker.Capabilities);
        }

        // Group members can be on different servers, so there is no one torrent to add a tracker to
        public bool CanExecuteAddNewTracker() => Torrent is { IsGroup: false } && CanExecuteAction("Add new tracker");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteAddNewTracker))]
        public async Task AddNewTracker()
        {
            var torrent = Torrent;
            if (torrent is not { IsGroup: false })
                return;

            var url = (await Views.TextInputDialog.Prompt(App.MainWindow, "RT# - Add a New Tracker", ("Tracker _URL:", "")))?[0];
            if (String.IsNullOrWhiteSpace(url))
                return;

            try {
                await torrent.DataOwner.Instance.Tracker.AddNewTracker(torrent.GetPluginModel(), url);
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Adding new tracker failed");
            }
        }

        public bool CanExecuteEnable() => CanExecuteAction("Enable");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteEnable))]
        public async Task Enable(IList In)
        {

        }

        public bool CanExecuteDisable() => CanExecuteAction("Disable");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteDisable))]
        public async Task Disable(IList In)
        {

        }

        public bool CanExecuteRemove() => CanExecuteAction("Remove");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteRemove))]
        public async Task Remove(IList In)
        {
            var trackers = In.Cast<Models.Tracker>().ToArray();

            if (trackers.Length != 1)
                return;

            var torrent = trackers[0].Torrent;
            var oldTracker = trackers[0].Uri;

            try {
                await torrent.DataOwner.Instance.Tracker.RemoveTracker(torrent.GetPluginModel(), oldTracker);
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Removing tracker failed");
            }
        }

        public bool CanExecuteReannounce() => CanExecuteAction("Reannounce");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteReannounce))]
        public async Task Reannounce(IList In)
        {
            var trackers = In.Cast<Models.Tracker>().ToArray();
        }

        [RelayCommand]
        public async Task SetName(IList In)
        {
            var trackers = In.Cast<Models.Tracker>().ToArray();

            if (trackers.Length != 1)
                return;

            var name = (await Views.TextInputDialog.Prompt(App.MainWindow, "RT# - Set Name", ($"_Name for {trackers[0].Domain}:", trackers[0].DisplayName ?? "")))?[0];
            if (name == null)
                return;

            using var scope = Core.ServiceProvider.CreateScope();
            var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();

            trackers[0].DisplayName = name;
            trackers[0].UpdateDisplay();
            SortTrackers();

            try {
                var trackerInfo = trackerDb.GetTrackerInfo(trackers[0].Domain);
                await trackerDb.AddOrUpdateTrackerInfo(trackers[0].Domain, new TrackerInfo(trackers[0].Domain, name, trackerInfo?.ImageHash));
                await TorrentListingViewModel.UpdateTrackersInTorrents();
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Setting tracker name failed");
            }
        }

        public bool CanExecuteSetIcon() => HasSelectedItem;
        [RelayCommand(CanExecute = nameof(CanExecuteSetIcon))]
        public async Task SetIcon(IList In)
        {
            using var scope = Core.ServiceProvider.CreateScope();
            var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();
            var imageCache = scope.ServiceProvider.GetRequiredService<ImageCache>();

            var trackers = In.Cast<Models.Tracker>().ToArray();

            if (trackers.Length != 1)
                return;

            var iconPath = await BrowseForIconDialog(App.MainWindow);
            if (iconPath == null)
                return;

            System.IO.Stream icon;
            try {
                icon = System.IO.File.OpenRead(iconPath);
            } catch (Exception ex) {
                Log.Logger.Error(ex, $"Failed to open file \"{iconPath}\"");
                return;
            }

            var trackerInfo = trackerDb.GetTrackerInfo(trackers[0].Domain);

            var img = await imageCache.AddImage(icon);
            if (img == null) {
                Log.Logger.Error("Invalid image");
                return;
            }

            foreach (var tracker in Trackers) {
                if (tracker.Domain != trackers[0].Domain)
                    continue;

                tracker.Icon = img.Value.Image;
            }

            await trackerDb.AddOrUpdateTrackerInfo(trackers[0].Domain, new TrackerInfo(trackers[0].Domain, trackerInfo?.Name, img.Value.Hash));
            await TorrentListingViewModel.UpdateTrackersInTorrents();
        }

        public bool CanExecuteFetchIcon() => HasSelectedItem;
        [RelayCommand(CanExecute = nameof(CanExecuteFetchIcon))]
        public async Task FetchIcon(IList In)
        {
            using var scope = Core.ServiceProvider.CreateScope();
            var trackerDb = scope.ServiceProvider.GetRequiredService<TrackerDb>();
            var imageCache = scope.ServiceProvider.GetRequiredService<ImageCache>();
            var favicon = scope.ServiceProvider.GetRequiredService<Core.Services.Favicon>();
            var domainParser = scope.ServiceProvider.GetRequiredService<Core.Services.DomainParser>();

            var domains = In.Cast<Models.Tracker>().Select(x => x.Domain).Distinct().ToArray();

            foreach (var domain in domains) {
                var domainInfo = domainParser.Parse(domain);

                if (domainInfo == null) {
                    Log.Logger.Warning($"Failed to parse domain \"{domain}\"");
                    continue;
                }

                var icon = await favicon.GetFavicon(domainInfo!.RegistrableDomain!);
                if (icon == null) {
                    Log.Logger.Warning($"No favicon found for domain \"{domainInfo!.RegistrableDomain}\"");
                    continue;
                }

                var trackerInfo = trackerDb.GetTrackerInfo(domain);

                var img = await imageCache.AddImage(icon);
                if (img == null) {
                    Log.Logger.Error($"Invalid image fetched for domain \"{domainInfo!.RegistrableDomain}\"");
                    continue;
                }

                foreach (var tracker in Trackers) {
                    if (tracker.Domain != domain)
                        continue;

                    tracker.Icon = img.Value.Image;
                }

                await trackerDb.AddOrUpdateTrackerInfo(domain, new TrackerInfo(domain, trackerInfo?.Name, img.Value.Hash));
            }

            await TorrentListingViewModel.UpdateTrackersInTorrents();
        }

        public bool CanExecuteReplaceTracker() => CanExecuteAction("Replace");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteReplaceTracker))]
        public async Task ReplaceTracker(IList In)
        {
            var trackers = In.Cast<Models.Tracker>().ToArray();

            if (trackers.Length != 1)
                return;

            var torrent = trackers[0].Torrent;
            var oldTracker = trackers[0].Uri;

            var newTracker = (await Views.TextInputDialog.Prompt(App.MainWindow, "RT# - Replace Tracker", ("_New tracker URL:", oldTracker)))?[0];
            if (String.IsNullOrWhiteSpace(newTracker) || newTracker == oldTracker)
                return;

            try {
                await torrent.DataOwner.Instance.Tracker.ReplaceTracker(torrent.GetPluginModel(), oldTracker, newTracker);
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Replacing tracker failed");
            }
        }
    }
}
