using Avalonia.Collections;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

using RTSharp.Shared.Abstractions;
using RTSharp.Shared.Utils;

using Serilog;

using System;
using System.Collections;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Peer = RTSharp.Models.Peer;
using System.Diagnostics.CodeAnalysis;

namespace RTSharp.ViewModels.TorrentListing
{
    public partial class TorrentPeersViewModel : ObservableObject
    {
        public ObservableCollection<Peer> Peers { get; } = new();
        public DataGridCollectionView PeersView { get; }
        public ComparerSortingAdapterFactory SortingAdapterFactory { get; }
        private IComparer<object>? SortComparer;

        [ObservableProperty]
        public partial Models.Torrent? Torrent { get; set; }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(BanPeerCommand))]
        public partial Peer? SelectedItem { get; set; }

        static readonly FrozenDictionary<string, Func<DataProviderPeerCapabilities, bool>> StrToCap = new Dictionary<string, Func<DataProviderPeerCapabilities, bool>>() {
            { "Add peers", x => x.AddPeer },
            { "Ban peer", x => x.BanPeer}
        }.ToFrozenDictionary();

        static bool CanExecuteAction(Models.Torrent? For, string Action)
        {
            Debug.Assert(StrToCap.ContainsKey(Action));

            if (For == null)
                return false;

            return StrToCap[Action](For.DataOwner.Instance.Peer.Capabilities);
        }

        // Group members can be on different servers, so there is no one torrent to add peers to
        public bool CanExecuteAddPeers() => Torrent is { IsGroup: false } && CanExecuteAction(Torrent, "Add peers");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteAddPeers))]
        public async Task AddPeers()
        {
            var torrent = Torrent;
            if (torrent is not { IsGroup: false })
                return;

            var text = (await Views.TextInputDialog.Prompt(App.MainWindow, "RT# - Add Peer", ("_Address (IP:port):", "")))?[0];
            if (text == null || !IPEndPoint.TryParse(text, out var endpoint))
                return;

            try {
                await torrent.DataOwner.Instance.Peer.AddPeer(torrent.GetPluginModel(), endpoint);
            } catch (Exception ex) {
                Log.Logger.Error(ex, "Adding peer failed");
            }
        }

        public bool CanExecuteBanPeer() => CanExecuteAction(SelectedItem?.Torrent, "Ban peer");
        [RelayCommand(AllowConcurrentExecutions = true, CanExecute = nameof(CanExecuteBanPeer))]
        public async Task BanPeer(IList Input)
        {
            var selected = new List<Peer>();
            foreach (var item in Input) {
                if (item is Peer peer)
                    selected.Add(peer);
            }

            foreach (var peer in selected) {
                try {
                    await peer.Torrent.DataOwner.Instance.Peer.BanPeer(peer.Torrent.GetPluginModel(), peer.IPPort);
                } catch (Exception ex) {
                    Log.Logger.Error(ex, "Banning peer {Peer} failed", peer.IPPortDisplay);
                }
            }
        }

        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(Peer))]
        [UnconditionalSuppressMessage("Trimming", "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code", Justification = "Accesses Peer")]
        public TorrentPeersViewModel()
        {
            PeersView = new DataGridCollectionView(Peers);
            SortingAdapterFactory = new ComparerSortingAdapterFactory(comparer => {
                SortComparer = comparer;
                SortPeers();
            });
        }

        public void SortPeers()
        {
            if (SortComparer != null)
                Peers.Sort(SortComparer);
        }

        public void InsertPeers(List<Peer> New)
        {
            if (SortComparer != null) {
                Peers.InsertSorted(CollectionsMarshal.AsSpan(New), SortComparer);
            } else {
                foreach (var peer in New)
                    Peers.Add(peer);
            }
        }
    }
}
