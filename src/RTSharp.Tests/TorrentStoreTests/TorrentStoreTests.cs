using Avalonia.Threading;

using RTSharp.Core.TorrentPolling;

using Xunit;

using Torrent = RTSharp.Models.Torrent;

namespace RTSharp.Tests.TorrentStoreTests;

public class TorrentStoreTests
{
    [Fact]
    public void AddedTorrentsAreListed() => TestUiThread.Run(() => {
        var h = new Utils();
        var a = h.Add("a");
        var b = h.Add("b");

        Assert.Equal(2, h.Rows.Count);
        Assert.Contains(a, h.Rows);
        Assert.Contains(b, h.Rows);
    });

    [Fact]
    public void AddedTorrentsAreSorted() => TestUiThread.Run(() => {
        var h = new Utils(Sort: Utils.BySize);
        var c = h.Add("c", 3);
        var a = h.Add("a", 1);
        var b = h.Add("b", 2);

        Assert.Equal<Torrent>([a, b, c], h.Rows);
    });

    [Fact]
    public void RefreshedTorrentMovesToItsSortedPlace() => TestUiThread.Run(() => {
        var h = new Utils(Sort: Utils.BySize);
        var a = h.Add("a", 1);
        var b = h.Add("b", 2);
        var c = h.Add("c", 3);

        a.Size = 5;
        h.Refresh(a);

        Assert.Equal<Torrent>([b, c, a], h.Rows);
    });

    [Fact]
    public void RemovedTorrentsLeave() => TestUiThread.Run(() => {
        var h = new Utils();
        var a = h.Add("a");
        var b = h.Add("b");

        h.Remove(a);

        Assert.Equal<Torrent>([b], h.Rows);
        Assert.False(h.InSource(a));
    });

    [Fact]
    public void RefreshedTorrentFollowsFilter() => TestUiThread.Run(() => {
        var h = new Utils();
        var a = h.Add("a");
        var b = h.Add("b");

        h.HiddenByFilter.Add(a);
        h.Refresh(a);
        Assert.Equal<Torrent>([b], h.Rows);

        // Hidden, but selection should still work
        Assert.True(h.InSource(a));

        h.HiddenByFilter.Remove(a);
        h.Refresh(a);
        Assert.Equal(2, h.Rows.Count);
    });

    [Fact]
    public void ChangedFilterRelists() => TestUiThread.Run(() => {
        var h = new Utils();
        var a = h.Add("a");
        var b = h.Add("b");

        h.HiddenByFilter.Add(a);
        h.ApplyFilter();

        Assert.Equal<Torrent>([b], h.Rows);
    });

    [Fact]
    public void LargeChangesRelist() => TestUiThread.Run(() => {
        var h = new Utils(Sort: Utils.BySize);
        var a = h.Add("a", 1000);

        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            for (var i = 0;i < 600;i++)
                s.Add(h.New($"t{i}", (ulong)i));
        });

        Assert.Equal(600, h.Rows.Count);
        Assert.False(h.InSource(a));
    });

    [Fact]
    public void TorrentRemovedAndAddedAgainIsListedOnce() => TestUiThread.Run(() => {
        var h = new Utils();
        var a = h.Add("a");

        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            s.Add(a);
        });

        Assert.Equal<Torrent>([a], h.Rows);
    });
}

public class TorrentStoreGroupingTests
{
    private static void AssertMembers(Torrent Group, params Torrent[] Members)
    {
        Assert.True(Group.IsGroup);
        Assert.True(Group.Members!.ToHashSet(ReferenceEqualityComparer.Instance).SetEquals(Members), $"Members of {Group.Name} differ");
    }

    [Fact]
    public void TorrentsSharingANameGetsAGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x", 1);
        var b = h.Add("x", 2);
        var c = h.Add("y", 5);

        var group = a.Group!;
        AssertMembers(group, a, b);
        Assert.Same(group, b.Group);
        Assert.Equal(3UL, group.Size);
        Assert.Equal<Torrent>([group, c], h.Rows);
    });

    [Fact]
    public void LoneTorrentHasNoGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");

        Assert.Null(a.Group);
        Assert.Equal<Torrent>([a], h.Rows);
    });

    [Fact]
    public void ExpandedGroupListsItsMembers() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true, Sort: Utils.BySize);
        var a = h.Add("x", 1);
        var b = h.Add("x", 2);
        var c = h.Add("y", 5);
        var group = a.Group!;

        h.SetExpanded(group, true);
        Assert.Equal<Torrent>([group, a, b, c], h.Rows);

        h.SetExpanded(group, false);
        Assert.Equal<Torrent>([group, c], h.Rows);
    });

    [Fact]
    public void GroupLeftWithOneMemberLosesItsSummaryRow() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;

        h.Remove(a);

        Assert.Null(b.Group);
        Assert.Equal<Torrent>([b], h.Rows);
        Assert.False(h.InSource(group));
    });

    [Fact]
    public void ReplacedLoneTorrentGetsNoGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var c = h.New("x");

        var groupChanges = 0;
        c.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(Torrent.Group))
                groupChanges++;
        };

        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            s.Add(c);
        });

        Assert.Equal<Torrent>([c], h.Rows);
        Assert.Equal(0, groupChanges);
    });

    [Fact]
    public void ReplacedMemberKeepsTheGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;
        h.SetExpanded(group, true);

        var c = h.New("x");
        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            s.Add(c);
        });

        Assert.Same(group, b.Group);
        Assert.Same(group, c.Group);
        Assert.True(group.IsExpanded);
        AssertMembers(group, b, c);
    });

    [Fact]
    public void GroupLosingEveryMemberToNewOnesKeepsTheGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;
        h.SetExpanded(group, true);

        var c = h.New("x");
        var d = h.New("x");
        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a), TorrentStore.GetKey(b)]);
            s.Add(c);
            s.Add(d);
        });

        Assert.Same(group, c.Group);
        Assert.True(group.IsExpanded);
        AssertMembers(group, c, d);
    });

    [Fact]
    public void TorrentRemovedAndAddedAgainStaysInItsGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;

        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            s.Add(a);
        });

        Assert.Same(group, a.Group);
        AssertMembers(group, a, b);
    });

    [Fact]
    public void TorrentRefreshedTwiceJoinsOnce() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var c = h.New("x");
        h.HiddenByFilter.Add(c);
        h.Edit(s => s.Add(c));

        h.HiddenByFilter.Remove(c);
        h.Refresh(c, c);

        AssertMembers(a.Group!, a, b, c);
    });

    [Fact]
    public void RenamedTorrentMovesToItsNewGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var c = h.Add("y");
        var oldGroup = a.Group!;

        a.Name = "y";
        h.Refresh(a);

        Assert.Null(b.Group);
        Assert.False(h.InSource(oldGroup));
        Assert.Same(a.Group, c.Group);
        AssertMembers(a.Group!, a, c);
    });

    [Fact]
    public void FilteredOutMembersLeaveTheGroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var c = h.Add("x");
        var group = a.Group!;

        h.HiddenByFilter.Add(a);
        h.Refresh(a);
        Assert.Null(a.Group);
        Assert.Same(group, b.Group);
        AssertMembers(group, b, c);

        h.HiddenByFilter.Add(b);
        h.Refresh(b);
        Assert.Null(c.Group);
        Assert.Equal<Torrent>([c], h.Rows);
        Assert.False(h.InSource(group));

        h.HiddenByFilter.Clear();
        h.ApplyFilter();
        AssertMembers(c.Group!, a, b, c);
    });

    [Fact]
    public void GroupFollowsItsMembersValues() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true, Sort: Utils.BySize);
        var a = h.Add("x", 1);
        var b = h.Add("x", 2);
        var c = h.Add("y", 10);
        var group = a.Group!;
        Assert.Equal<Torrent>([group, c], h.Rows);

        a.Size = 20;
        h.Refresh(a);

        Assert.Same(group, a.Group);
        Assert.Equal(22UL, group.Size);
        Assert.Equal<Torrent>([c, group], h.Rows);
    });

    [Fact]
    public void ExpandedMembersFollowTheirValues() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true, Sort: Utils.BySize);
        var a = h.Add("x", 1);
        var b = h.Add("x", 2);
        var group = a.Group!;
        h.SetExpanded(group, true);
        Assert.Equal<Torrent>([group, a, b], h.Rows);

        a.Size = 5;
        h.Refresh(a);

        Assert.Equal<Torrent>([group, b, a], h.Rows);
    });

    [Fact]
    public void SummaryRowKeepsItsStateAcrossRelisting() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x", 1);
        var b = h.Add("x", 2);
        var c = h.Add("x", 3);
        var group = a.Group!;
        h.SetExpanded(group, true);

        h.SetSort(Utils.BySize);
        Assert.Same(group, a.Group);
        Assert.True(group.IsExpanded);

        h.HiddenByFilter.Add(a);
        h.ApplyFilter();
        Assert.Same(group, b.Group);
        Assert.True(group.IsExpanded);
        AssertMembers(group, b, c);
    });

    [Fact]
    public void TurningGroupingOffAndOnRelists() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;

        h.SetGroupByName(false);
        Assert.Null(a.Group);
        Assert.Equal(2, h.Rows.Count);
        Assert.False(h.InSource(group));

        h.SetGroupByName(true);
        AssertMembers(a.Group!, a, b);
    });

    [Fact]
    public void LargeChangesRegroup() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var group = a.Group!;

        h.Edit(s => {
            s.RemoveKeys([TorrentStore.GetKey(a)]);
            for (var i = 0;i < 600;i++)
                s.Add(h.New($"t{i}"));
        });

        Assert.Null(b.Group);
        Assert.False(h.InSource(group));
        Assert.Equal(601, h.Rows.Count);
    });

    [Fact]
    public void RelistingBeforePendingChangesApply() => TestUiThread.Run(() => {
        var h = new Utils(GroupByName: true);
        var a = h.Add("x");
        var b = h.Add("x");
        var c = h.Add("x");
        var group = a.Group!;

        // Relisted from the store while the removal waits on the UI thread
        h.Store.Edit(h.Dp, s => s.RemoveKeys([TorrentStore.GetKey(a)]));
        h.ApplyFilter(); // Rebuild
        AssertMembers(group, b, c);

        Dispatcher.UIThread.RunJobs();
        h.Verify();
        AssertMembers(group, b, c);

        var d = h.New("x");
        h.Store.Edit(h.Dp, s => s.Add(d));
        h.ApplyFilter(); // Rebuild
        AssertMembers(group, b, c, d);

        Dispatcher.UIThread.RunJobs();
        h.Verify();
        AssertMembers(group, b, c, d);
    });
}
