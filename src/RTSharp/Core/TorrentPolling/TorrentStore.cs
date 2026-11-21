using Avalonia.Controls.DataGridSelection;
using Avalonia.Threading;

using RTSharp.Models;
using RTSharp.Plugin;
using RTSharp.Shared.Abstractions;
using RTSharp.Shared.Utils;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;

namespace RTSharp.Core.TorrentPolling;

public record class TorrentStoreChangeSet
{
    public TorrentStoreChangeSet(
        IReadOnlyList<Models.Torrent> Added,
        IReadOnlyList<Models.Torrent> Refreshed,
        IReadOnlyList<Models.Torrent> Removed,
        RTSharpDataProvider DataProvider)
    {
        this.Added = Added;
        this.Refreshed = Refreshed;
        this.Removed = Removed;
        this.DataProvider = DataProvider;
    }

    public IReadOnlyList<Models.Torrent> Added { get; }
    public IReadOnlyList<Models.Torrent> Refreshed { get; }
    public IReadOnlyList<Models.Torrent> Removed { get; }
    public RTSharpDataProvider DataProvider { get; }

    public bool IsEmpty => Added.Count == 0 && Refreshed.Count == 0 && Removed.Count == 0;
}

public sealed class TorrentStore
{
    private const int ResetThreshold = 500;

    // reentrant lock
    private readonly object Lock = new();
    private readonly Dictionary<GlobalTorrentKey, Models.Torrent> InternalDict = new(new GlobalTorrentKeyComparer());
    private List<Models.Torrent> PendingAdded = new();
    private List<Models.Torrent> PendingRefreshed = new();
    private List<Models.Torrent> PendingRemoved = new();

    private readonly Dictionary<Models.Torrent, (ulong DL, ulong UP)> CountedSpeeds = new(ReferenceEqualityComparer.Instance);
    private ulong TotalDLSpeed;
    private ulong TotalUPSpeed;
#if DEBUG
    private bool InEdit;
#endif

    private readonly VisibleCollection Visible = new();
    private readonly ReadOnlyVisibleCollection _readOnly;
    private Func<Models.Torrent, bool> FxFilter = static _ => true;
    private IComparer<Models.Torrent> SortComparer = Comparer<Models.Torrent>.Create(static (_, _) => 0);
    private bool HasSort;

    private bool GroupByName;
    
    /*
     * While grouping by name, the row of each name from the torrent itself or a group.
     * Used between changes and only holds torrents the listing shows, members of collapsed groups included
     */
    private readonly Dictionary<string, Models.Torrent> NameRows = [];
    private readonly IComparer<Models.Torrent> GroupedComparer;

    public event EventHandler<TorrentStoreChangeSet>? Changed;

    public TorrentStore()
    {
        _readOnly = new ReadOnlyVisibleCollection(Visible, this);

        GroupedComparer = Comparer<Models.Torrent>.Create((a, b) => {
            var topA = a.Group ?? a;
            var topB = b.Group ?? b;

            if (!ReferenceEquals(topA, topB)) {
                var order = SortComparer.Compare(topA, topB);
                return order != 0 ? order : String.CompareOrdinal(topA.Name, topB.Name);
            }

            if (ReferenceEquals(a, b))
                return 0;
            if (ReferenceEquals(a, topA))
                return -1;
            if (ReferenceEquals(b, topB))
                return 1;
            return SortComparer.Compare(a, b);
        });
    }

    public ReadOnlyObservableCollection<Models.Torrent> VisibleItems => _readOnly;

    public List<Models.Torrent> GetSnapshot()
    {
        lock (Lock) {
            var snapshot = new List<Models.Torrent>(InternalDict.Count);
            snapshot.AddRange(InternalDict.Values);
            return snapshot;
        }
    }

    public (ulong DLSpeed, ulong UPSpeed) GetTotalSpeeds()
    {
        lock (Lock) {
            return (TotalDLSpeed, TotalUPSpeed);
        }
    }

    private void ApplyTotals(TorrentStoreChangeSet changes)
    {
        lock (Lock) {
            foreach (var torrent in changes.Removed) {
                if (CountedSpeeds.Remove(torrent, out var counted)) {
                    TotalDLSpeed -= counted.DL;
                    TotalUPSpeed -= counted.UP;
                }
            }

            foreach (var torrent in changes.Added)
                CountTorrent(torrent);
            foreach (var torrent in changes.Refreshed)
                CountTorrent(torrent);

#if DEBUG
            VerifyTotals();
#endif
        }
    }

    private void CountTorrent(Models.Torrent torrent)
    {
        var pending = torrent.PendingChanges;
        var dl = pending == null ? torrent.DLSpeed : pending.DLSpeed;
        var up = pending == null ? torrent.UPSpeed : pending.UPSpeed;

        ref var counted = ref CollectionsMarshal.GetValueRefOrAddDefault(CountedSpeeds, torrent, out var exists);

        if (exists) {
            TotalDLSpeed += dl - counted.DL;
            TotalUPSpeed += up - counted.UP;
        } else {
            TotalDLSpeed += dl;
            TotalUPSpeed += up;
        }

        counted = (dl, up);
    }

    private void ResyncTotals()
    {
        lock (Lock) {
            CountedSpeeds.Clear();

            ulong dl = 0, up = 0;
            foreach (var torrent in InternalDict.Values) {
                var pending = torrent.PendingChanges;
                var speeds = pending == null ? (torrent.DLSpeed, torrent.UPSpeed) : (pending.DLSpeed, pending.UPSpeed);

                CountedSpeeds[torrent] = speeds;
                dl += speeds.DLSpeed;
                up += speeds.UPSpeed;
            }

            TotalDLSpeed = dl;
            TotalUPSpeed = up;
        }
    }

#if DEBUG
    private void VerifyTotals()
    {
        ulong dl = 0, up = 0;
        foreach (var torrent in InternalDict.Values) {
            var pending = torrent.PendingChanges;
            dl += pending == null ? torrent.DLSpeed : pending.DLSpeed;
            up += pending == null ? torrent.UPSpeed : pending.UPSpeed;
        }

        /*Debug.Assert(TotalDLSpeed == dl, $"Incremental DL total {TotalDLSpeed} != actual {dl}");
        Debug.Assert(TotalUPSpeed == up, $"Incremental UP total {TotalUPSpeed} != actual {up}");*/
        Debug.Assert(CountedSpeeds.Count == InternalDict.Count, $"Counted {CountedSpeeds.Count} torrents != stored {InternalDict.Count}");
    }
#endif

    public bool TryGet(GlobalTorrentKey key, [MaybeNullWhen(false)] out Models.Torrent torrent)
    {
        lock (Lock) {
            return InternalDict.TryGetValue(key, out torrent);
        }
    }

    public void ApplySort(IComparer<Models.Torrent> comparer, bool hasSort)
    {
        SortComparer = comparer ?? Comparer<Models.Torrent>.Create(static (_, _) => 0);
        HasSort = hasSort;
        Rebuild();
    }

    public void ApplyFilter(Func<Models.Torrent, bool> predicate)
    {
        FxFilter = predicate ?? (static _ => true);
        Rebuild();
    }

    public void SetGroupByName(bool Enabled)
    {
        if (GroupByName == Enabled)
            return;

        GroupByName = Enabled;
        Rebuild();
    }

    public void SetExpanded(Models.Torrent Group, bool Expanded)
    {
        if (Group.IsExpanded == Expanded)
            return;

        Group.IsExpanded = Expanded;

        if (Group.VisibleIndex < 0)
            return;

        if (Expanded) {
            var members = Group.Members!.ToArray();
            Array.Sort(members, GroupedComparer);
            for (var i = 0;i < members.Length;i++)
                Visible.Insert(Group.VisibleIndex + 1 + i, members[i]);
        } else {
            var members = Group.Members!.Where(x => x.VisibleIndex >= 0).ToList();
            members.Sort((a, b) => b.VisibleIndex.CompareTo(a.VisibleIndex));
            foreach (var t in members)
                Visible.RemoveAt(t.VisibleIndex);
        }
    }

    public void Edit(RTSharpDataProvider Dp, Action<TorrentStore> Update)
    {
#if DEBUG
        if (InEdit)
            throw new InvalidOperationException("Nested edits are not allowed.");
        InEdit = true;
#endif

        TorrentStoreChangeSet changeSet;
        lock (Lock) {
            Update(this);

            changeSet = new TorrentStoreChangeSet(PendingAdded, PendingRefreshed, PendingRemoved, Dp);
            PendingAdded = [];
            PendingRefreshed = [];
            PendingRemoved = [];

            // Nothing shows or reads a new torrent before this lock is released, so it takes its values here, off the UI thread
            foreach (var t in changeSet.Added)
                t.CommitUIChanges();

            ApplyTotals(changeSet);
        }
#if DEBUG
        InEdit = false;
#endif

        if (changeSet.IsEmpty)
            return;

        Dispatcher.UIThread.Post(() => {
            lock (Lock) {
                foreach (var t in changeSet.Refreshed)
                    t.CommitUIChanges();
            }

            Changed?.Invoke(this, changeSet);
            ApplyChanges(changeSet);
        });
    }

    public void Add(Models.Torrent torrent)
    {
        ArgumentNullException.ThrowIfNull(torrent);
#if DEBUG
        if (!InEdit)
            throw new InvalidOperationException("Must be in edit");
#endif

        InternalDict.Add(GetKey(torrent), torrent);
        PendingAdded.Add(torrent);
    }

    public void RemoveKeys(IEnumerable<GlobalTorrentKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
#if DEBUG
        if (!InEdit)
            throw new InvalidOperationException("Must be in edit");
#endif

        foreach (var key in keys) {
            if (InternalDict.Remove(key, out var removed))
                PendingRemoved.Add(removed);
        }
    }

    public void Refresh(Models.Torrent torrent)
    {
        ArgumentNullException.ThrowIfNull(torrent);
#if DEBUG
        if (!InEdit)
            throw new InvalidOperationException("Must be in edit");
#endif

        if (InternalDict.ContainsKey(GetKey(torrent)))
            PendingRefreshed.Add(torrent);
    }

    private void ApplyChanges(TorrentStoreChangeSet changes)
    {
        var total = changes.Added.Count + changes.Refreshed.Count + changes.Removed.Count;
        if (total >= ResetThreshold) {
            Rebuild();
            return;
        }

        if (GroupByName) {
            // Refreshed torrents staying in their group keep their rows, which only move
            var moved = new List<Models.Torrent>();
            var touched = new List<Models.Torrent>();
            foreach (var t in changes.Refreshed) {
                if ((FxFilter(t) ? t.Name : null) != t.GroupName)
                    moved.Add(t);
                else if (t.GroupName != null)
                    touched.Add(t);
            }

            var changedNames = new HashSet<string>();
            foreach (var list in (ReadOnlySpan<IReadOnlyList<Models.Torrent>>)[changes.Added, moved, changes.Removed]) {
                foreach (var t in list) {
                    if (t.GroupName != null)
                        changedNames.Add(t.GroupName);
                    changedNames.Add(t.Name);
                }
            }

            var listed = new List<Models.Torrent>();
            if (changedNames.Count != 0) {
                // Groups and members of these groups that the listing shows now
                var stale = new List<Models.Torrent>();
                foreach (var name in changedNames) {
                    if (!NameRows.TryGetValue(name, out var row))
                        continue;

                    if (row.VisibleIndex >= 0)
                        stale.Add(row);
                    if (row.IsGroup) {
                        foreach (var t in row.MemberList!) {
                            if (t.VisibleIndex >= 0)
                                stale.Add(t);
                        }
                    }
                }

                Regroup(changes.Removed, [changes.Added, moved]);

                foreach (var name in changedNames)
                    ListName(name, listed);

                var listedSet = new HashSet<Models.Torrent>(listed, ReferenceEqualityComparer.Instance);
                stale.RemoveAll(listedSet.Contains);
                stale.Sort((a, b) => b.VisibleIndex.CompareTo(a.VisibleIndex));

                Visible.BeginBatch();
                {
                    foreach (var t in stale)
                        RemoveVisible(t);
                    foreach (var t in listed) {
                        if (t.VisibleIndex < 0)
                            Visible.Add(t);
                    }
                }
                Visible.EndBatch();
            }

            // Summary rows of groups that were not listed again take their members' new values
            HashSet<Models.Torrent>? summarized = null;
            for (int i = 0, count = touched.Count;i < count;i++) {
                var t = touched[i];
                var group = t.Group;
                if (group == null || changedNames.Contains(t.GroupName!))
                    continue;

                summarized ??= new(ReferenceEqualityComparer.Instance);
                if (!summarized.Add(group))
                    continue;

                group.SummarizeMembers();
                touched.Add(group);
                if (group.IsExpanded)
                    touched.AddRange(group.MemberList!);
            }

            // A summary row moves with its values, and its members with it
            Rerank([listed, touched], GroupedComparer);
        } else {
            Visible.BeginBatch(); {
                var removed = (List<Models.Torrent>)changes.Removed;

                // Evaluate filter on Refreshed so they sort and execute with explicit removes
                foreach (var t in changes.Refreshed) {
                    if (t.VisibleIndex >= 0 && !FxFilter(t))
                        removed.Add(t);
                }

                /*
                 * Sort descending so that each removal leaves earlier indices untouched, keeping
                 * VisibleIndex values accurate for subsequent removals without re-indexing
                 */
                if (removed.Count > 1)
                    removed.Sort((a, b) => b.VisibleIndex.CompareTo(a.VisibleIndex));

                foreach (var t in removed)
                    RemoveVisible(t);
                foreach (var t in changes.Added) {
                    if (!FxFilter(t))
                        continue;

                    AddVisible(t);
                }

                // Add to visible if refreshed item now passed the filter
                foreach (var t in changes.Refreshed) {
                    if (t.VisibleIndex < 0 && FxFilter(t))
                        AddVisible(t);
                }
            } Visible.EndBatch();

            if (!HasSort)
                return;

            Rerank([changes.Added, changes.Refreshed], SortComparer);
        }
    }

    /// <summary>
    /// Takes <paramref name="Removed"/> out of the groups they are in, and puts <paramref name="Changed"/> in the group of their name
    /// if FxFilter accepts them
    /// </summary>
    private void Regroup(IReadOnlyList<Models.Torrent> Removed, ReadOnlySpan<IReadOnlyList<Models.Torrent>> Changed)
    {
        var joining = new List<(Models.Torrent Torrent, string Name)>();
        var shrunk = new List<string>();

        void move(Models.Torrent Torrent, string? Name)
        {
            var old = Torrent.GroupName;
            if (old == Name)
                return;

            if (old != null) {
                var row = NameRows[old];
                if (row.IsGroup) {
                    var members = row.MemberList!;
                    members.Remove(Torrent);
                    if (members.Count < 2)
                        shrunk.Add(old);
                } else
                    NameRows.Remove(old);

                Torrent.GroupName = null;
                Torrent.Group = null;
            }

            if (Name != null)
                joining.Add((Torrent, Name));
        }

        // 1. Torrents changing group leave their old one and wait to join their new one
        foreach (var t in Removed)
            move(t, null);
        foreach (var list in Changed) {
            foreach (var t in list)
                move(t, FxFilter(t) ? t.Name : null);
        }

        // 2. Torrents join their new groups. All have left their old ones, so a group only gets a summary row once it ends up with two or more members
        foreach (var (t, name) in joining) {
            // Joined already through an earlier entry of the same torrent
            if (t.GroupName != null)
                continue;

            ref var row = ref CollectionsMarshal.GetValueRefOrAddDefault(NameRows, name, out _);
            if (row == null)
                row = t;
            else if (row.IsGroup) {
                row.MemberList!.Add(t);
                t.Group = row;
            } else {
                var lone = row;
                row = Models.Torrent.NewGroup([lone, t]);
                lone.Group = row;
                t.Group = row;
            }
            t.GroupName = name;
        }

        // 3. Groups left with fewer than two members lose their summary row. Only now is it known how many members they end up with, so a group that keeps two or more keeps its summary row and its state
        foreach (var name in shrunk) {
            if (!NameRows.TryGetValue(name, out var row) || !row.IsGroup)
                continue;

            var members = row.MemberList!;
            if (members.Count == 0)
                NameRows.Remove(name);
            else if (members.Count == 1) {
                NameRows[name] = members[0];
                members[0].Group = null;
            }
        }
    }

    /// <summary>
    /// Summarizes a group and adds the rows it lists
    /// </summary>
    private void ListName(string Name, List<Models.Torrent> Rows)
    {
        if (!NameRows.TryGetValue(Name, out var row))
            return;

        Rows.Add(row);
        if (!row.IsGroup)
            return;

        row.SummarizeMembers();
        if (row.IsExpanded)
            Rows.AddRange(row.MemberList!);
    }

    /// <summary>
    /// Moves listed torrents out of place to where <paramref name="Comparer"/> puts them, the rest of the list being in order
    /// </summary>
    private void Rerank(ReadOnlySpan<IReadOnlyList<Models.Torrent>> Touched, IComparer<Models.Torrent> Comparer)
    {
        var touchedCount = 0;
        foreach (var list in Touched)
            touchedCount += list.Count;

        // Touched torrents are marked as changed and then sorted amongst themselves
        var count = Visible.Count;
        var rented = ArrayPool<int>.Shared.Rent(count * 2);
        var changed = ArrayPool<Models.Torrent>.Shared.Rent(touchedCount);
        try {
            Span<int> buffer = rented;

            // Marks changed torrents with 1 until every index is given its rank
            var ranks = buffer[..count];
            ranks.Clear();
            var changedCount = 0;
            foreach (var list in Touched) {
                foreach (var t in list) {
                    if (t.VisibleIndex >= 0 && ranks[t.VisibleIndex] == 0) {
                        ranks[t.VisibleIndex] = 1;
                        changedCount++;
                    }
                }
            }

            if (changedCount == 0)
                return;

            var unchangedCount = count - changedCount;
            var unchanged = buffer.Slice(count, unchangedCount);
            var changedIndices = buffer.Slice(count + unchangedCount, changedCount);
            for (int x = 0, u = 0, c = 0;x < count;x++) {
                if (ranks[x] == 0)
                    unchanged[u++] = x;
                else {
                    changedIndices[c] = x;
                    changed[c++] = Visible[x];
                }
            }

            changed.AsSpan(0, changedCount).SortStable(changedIndices, Comparer);

            // Find out target indexes
            var from = 0;
            for (var c = 0;c < changedCount;c++) {
                var torrent = changed[c];
                var index = changedIndices[c];

                int lo = from, hi = unchangedCount;
                while (lo < hi) {
                    var mid = (lo + hi) / 2;
                    var order = Comparer.Compare(Visible[unchanged[mid]], torrent);
                    if (order < 0 || order == 0 && unchanged[mid] < index)
                        lo = mid + 1;
                    else
                        hi = mid;
                }

                for (;from < lo;from++)
                    ranks[unchanged[from]] = from + c;
                ranks[index] = lo + c;
            }
            for (;from < unchangedCount;from++)
                ranks[unchanged[from]] = from + changedCount;

            // Sort
            Visible.MoveToRanks(ranks);
        } finally {
            ArrayPool<int>.Shared.Return(rented);
            ArrayPool<Models.Torrent>.Shared.Return(changed, true);
        }
    }

    private void Rebuild()
    {
        ResyncTotals();

        var snapshot = GetSnapshot();

        if (!GroupByName) {
            foreach (var row in NameRows.Values) {
                if (!row.IsGroup) {
                    row.GroupName = null;
                    continue;
                }

                foreach (var t in row.MemberList!) {
                    t.GroupName = null;
                    t.Group = null;
                }
            }
            NameRows.Clear();

            var visible = new List<Models.Torrent>(snapshot.Count);
            foreach (var t in snapshot) {
                if (FxFilter(t))
                    visible.Add(t);
            }

            if (HasSort)
                visible.Sort(SortComparer);
            Visible.ResetWith(visible);
            return;
        }

        // Torrents removed from the store since they were grouped
        var gone = new List<Models.Torrent>();
        if (NameRows.Count != 0) {
            var stored = new HashSet<Models.Torrent>(snapshot, ReferenceEqualityComparer.Instance);
            foreach (var row in NameRows.Values) {
                if (!row.IsGroup) {
                    if (!stored.Contains(row))
                        gone.Add(row);
                    continue;
                }

                foreach (var t in row.MemberList!) {
                    if (!stored.Contains(t))
                        gone.Add(t);
                }
            }
        }

        Regroup(gone, [snapshot]);

        var rows = new List<Models.Torrent>(snapshot.Count);
        foreach (var name in NameRows.Keys)
            ListName(name, rows);

        rows.Sort(GroupedComparer);
        Visible.ResetWith(rows);
    }

    private void AddVisible(Models.Torrent torrent)
    {
        if (!HasSort) {
            Visible.Add(torrent);
        } else {
            var pos = Visible.BinarySearch(torrent, SortComparer);
            Visible.Insert(pos < 0 ? ~pos : pos, torrent);
        }
    }

    private void RemoveVisible(Models.Torrent torrent)
    {
        var index = torrent.VisibleIndex;
        if (index >= 0)
            Visible.RemoveAt(index);
    }

    internal static GlobalTorrentKey GetKey(Models.Torrent torrent) => new(torrent.Hash, torrent.DataOwner.Host.InstanceId);

    internal sealed class GlobalTorrentKeyComparer : IEqualityComparer<GlobalTorrentKey>
    {
        public bool Equals(GlobalTorrentKey x, GlobalTorrentKey y)
            => x.DataProviderInstanceId == y.DataProviderInstanceId && HashEqualityComparer.Instance.Equals(x.InfoHash, y.InfoHash);

        public int GetHashCode(GlobalTorrentKey obj)
            => HashCode.Combine(obj.DataProviderInstanceId, HashEqualityComparer.Instance.GetHashCode(obj.InfoHash));
    }

    private sealed class ReadOnlyVisibleCollection : ReadOnlyObservableCollection<Models.Torrent>, IDataGridSourceMembership
    {
        private readonly TorrentStore Store;

        public ReadOnlyVisibleCollection(VisibleCollection list, TorrentStore store) : base(list)
        {
            Store = store;
        }

        public bool ContainsSourceItem(object item) =>
            item is Models.Torrent torrent && (torrent.IsGroup ?
                Store.NameRows.TryGetValue(torrent.Name, out var row) && ReferenceEquals(row, torrent) :
                Store.TryGet(GetKey(torrent), out var stored) && ReferenceEquals(stored, torrent));
    }

    private sealed class VisibleCollection : ObservableCollection<Models.Torrent>
    {
        private bool InBatch;

        public int BinarySearch(Models.Torrent item, IComparer<Models.Torrent> comparer) => ((List<Models.Torrent>)Items).BinarySearch(item, comparer);

        public void BeginBatch() => InBatch = true;

        public void EndBatch()
        {
            InBatch = false;
            var list = (List<Models.Torrent>)Items;
            for (var i = 0; i < list.Count; i++)
                list[i].VisibleIndex = i;
        }

        public void ResetWith(IReadOnlyList<Models.Torrent> items)
        {
            foreach (var t in (List<Models.Torrent>)Items)
                t.VisibleIndex = -1;

            Items.Clear();
            for (var i = 0; i < items.Count; i++) {
                items[i].VisibleIndex = i;
                Items.Add(items[i]);
            }

            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        protected override void InsertItem(int index, Models.Torrent item)
        {
            base.InsertItem(index, item);
            if (InBatch)
                return;

            var list = (List<Models.Torrent>)Items;
            for (var i = index; i < list.Count; i++)
                list[i].VisibleIndex = i;
        }

        protected override void RemoveItem(int index)
        {
            this[index].VisibleIndex = -1;
            base.RemoveItem(index);
            if (InBatch)
                return;

            var list = (List<Models.Torrent>)Items;
            for (var i = index; i < list.Count; i++)
                list[i].VisibleIndex = i;
        }

        protected override void SetItem(int index, Models.Torrent item)
        {
            this[index].VisibleIndex = -1;
            base.SetItem(index, item);
            item.VisibleIndex = index;
        }

        protected override void MoveItem(int oldIndex, int newIndex)
        {
            base.MoveItem(oldIndex, newIndex);
            var low = Math.Min(oldIndex, newIndex);
            var high = Math.Max(oldIndex, newIndex);
            var list = (List<Models.Torrent>)Items;
            for (var i = low; i <= high; i++)
                list[i].VisibleIndex = i;
        }

        protected override void ClearItems()
        {
            foreach (var t in (List<Models.Torrent>)Items)
                t.VisibleIndex = -1;
            base.ClearItems();
        }
    }
}
