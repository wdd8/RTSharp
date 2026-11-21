using System.Security.Cryptography;

using Avalonia.Controls.DataGridSelection;
using Avalonia.Threading;

using RTSharp.Core.TorrentPolling;

using Xunit;

using Torrent = RTSharp.Models.Torrent;

namespace RTSharp.Tests.TorrentStoreTests;

internal sealed class Utils
{
    private static readonly IComparer<Torrent> NoSort = Comparer<Torrent>.Create(static (_, _) => 0);

    public static readonly IComparer<Torrent> BySize = Comparer<Torrent>.Create(static (a, b) => a.Size.CompareTo(b.Size));

    public TorrentStore Store { get; } = new();

    public TestDataProvider Dp { get; } = new();

    public HashSet<Torrent> HiddenByFilter { get; } = new(ReferenceEqualityComparer.Instance);

    private IComparer<Torrent>? CurrentSort;

    private bool GroupByName;

    public Utils(bool GroupByName = false, IComparer<Torrent>? Sort = null)
    {
        Store.ApplyFilter(t => !HiddenByFilter.Contains(t));
        if (Sort != null)
            SetSort(Sort);
        if (GroupByName)
            SetGroupByName(true);
    }

    public IReadOnlyList<Torrent> Rows => Store.VisibleItems;

    public bool InSource(Torrent Row) => ((IDataGridSourceMembership)Store.VisibleItems).ContainsSourceItem(Row);

    public Torrent New(string Name, ulong Size = 0) => new(RandomNumberGenerator.GetBytes(20), Dp) {
        Name = Name,
        Size = Size,
        Comment = ""
    };

    public Torrent Add(string Name, ulong Size = 0)
    {
        var torrent = New(Name, Size);
        Edit(s => s.Add(torrent));
        return torrent;
    }

    public void Edit(Action<TorrentStore> Update)
    {
        Store.Edit(Dp, Update);
        Dispatcher.UIThread.RunJobs();
        Verify();
    }

    public void Refresh(params Torrent[] Torrents) => Edit(s => {
        foreach (var t in Torrents)
            s.Refresh(t);
    });

    public void Remove(params Torrent[] Torrents) => Edit(s =>
        s.RemoveKeys([.. Torrents.Select(TorrentStore.GetKey)])
    );

    public void ApplyFilter()
    {
        Store.ApplyFilter(t => !HiddenByFilter.Contains(t));
        Verify();
    }

    public void SetSort(IComparer<Torrent>? Comparer)
    {
        CurrentSort = Comparer;
        Store.ApplySort(Comparer ?? NoSort, Comparer != null);
        Verify();
    }

    public void SetGroupByName(bool Enabled)
    {
        GroupByName = Enabled;
        Store.SetGroupByName(Enabled);
        Verify();
    }

    public void SetExpanded(Torrent Group, bool Expanded)
    {
        Store.SetExpanded(Group, Expanded);
        Verify();
    }

    /// <summary>
    /// Checks the listing against the torrents in the store
    /// </summary>
    public void Verify()
    {
        var rows = Store.VisibleItems;
        var stored = Store.GetSnapshot();
        var shown = stored.Where(t => !HiddenByFilter.Contains(t)).ToHashSet<Torrent>(ReferenceEqualityComparer.Instance);
        var sort = CurrentSort ?? NoSort;

        Assert.Equal(rows.Count, rows.Distinct(ReferenceEqualityComparer.Instance).Count());
        for (var i = 0;i < rows.Count;i++) {
            Assert.Equal(i, rows[i].VisibleIndex);
            Assert.True(InSource(rows[i]), $"Row {i} ({rows[i].Name}) is not in the source");
        }
        foreach (var t in stored) {
            if (!rows.Contains(t))
                Assert.Equal(-1, t.VisibleIndex);
        }

        if (!GroupByName) {
            Assert.Equal(shown.Count, rows.Count);
            for (var i = 0;i < rows.Count;i++) {
                var t = rows[i];
                Assert.False(t.IsGroup);
                Assert.True(shown.Contains(t), $"{t.Name} is listed but filtered out or not stored");
                Assert.Null(t.Group);
                Assert.Null(t.GroupName);

                if (i > 0 && CurrentSort != null)
                    Assert.True(CurrentSort.Compare(rows[i - 1], t) <= 0, $"Rows {i - 1} and {i} are out of order");
            }
            return;
        }

        var tops = rows.Where(r => r.Group == null).ToList();
        Assert.Equal(tops.Count, tops.Select(r => r.Name).Distinct().Count());
        Assert.Equal(rows.Count, tops.Count + tops.Where(t => t.IsGroup && t.IsExpanded).Sum(t => t.MemberCount));

        var covered = new HashSet<Torrent>(ReferenceEqualityComparer.Instance);
        foreach (var top in tops) {
            if (!top.IsGroup) {
                Assert.True(shown.Contains(top), $"{top.Name} is listed but filtered out or not stored");
                Assert.Equal(top.Name, top.GroupName);
                Assert.True(covered.Add(top));
                continue;
            }

            var members = top.Members!;
            Assert.True(members.Count >= 2, $"Summary row of {top.Name} has {members.Count} members");
            foreach (var m in members) {
                Assert.True(shown.Contains(m), $"{m.Name} is grouped but filtered out or not stored");
                Assert.Same(top, m.Group);
                Assert.Equal(top.Name, m.Name);
                Assert.Equal(top.Name, m.GroupName);
                Assert.True(covered.Add(m), $"{m.Name} is listed under more than one row");
            }

            Assert.Equal(members.Aggregate(0UL, (sum, m) => sum + m.Size), top.Size);
            Assert.Equal(members.Count, top.MemberCount);

            if (top.IsExpanded) {
                var listed = rows.Skip(top.VisibleIndex + 1).Take(members.Count).ToList();
                Assert.True(listed.ToHashSet(ReferenceEqualityComparer.Instance).SetEquals(members), $"Members of {top.Name} do not follow its summary row");
                for (var i = 1;i < listed.Count;i++)
                    Assert.True(sort.Compare(listed[i - 1], listed[i]) <= 0, $"Members of {top.Name} are out of order");
            } else {
                foreach (var m in members)
                    Assert.Equal(-1, m.VisibleIndex);
            }
        }
        Assert.True(covered.SetEquals(shown), "Listed torrents differ from the torrents the filter accepts");

        for (var i = 1;i < tops.Count;i++) {
            var order = sort.Compare(tops[i - 1], tops[i]);
            Assert.True(order < 0 || order == 0 && String.CompareOrdinal(tops[i - 1].Name, tops[i].Name) < 0, $"{tops[i - 1].Name} and {tops[i].Name} are out of order");
        }
    }
}
