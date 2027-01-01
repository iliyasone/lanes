using Lanes.Core;
using Xunit;

public class AgentLayoutTests
{
    readonly Guid[] ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();

    LaneMap Map() => new()
    {
        Lanes = new()
        {
            new() { Desktops = new() { ids[1] }, Current = ids[1] },
            new() { Desktops = new() { ids[0], ids[2] }, Current = ids[0] },
            new() { Desktops = new() { ids[3], ids[4] }, Current = ids[3] }
        }
    };

    [Fact]
    public void RankAndNeighborsUseTwoDifferentOrders()
    {
        var map = AgentLayout.Read(Map().Save(), ids, ids[0]);
        Assert.Equal(new[] { 2, 1, 3, 4, 5 }, map.Rows.SelectMany(x => x).Select(d => d.Number));
        Assert.Equal(1, map.CurrentDesktop);
        Assert.Equal(new AgentDesktop(ids[3], 4, 3, 1, 0, null, 5, 1, null), map.Find(ids[3]));
        Assert.Equal(new AgentDesktop(ids[4], 5, 3, 2, 1, 4, null, 1, null), map.Find(ids[4]));
        Assert.Equal(4, map.Find(ids[2])!.Down);
        Assert.Null(map.Find(Guid.NewGuid()));
    }

    [Fact]
    public void CurrentLaneLeadsTheFileAndRowsStayAlignedToTheirLastVisit()
    {
        var source = Map();
        source.Lanes[1].Current = ids[2];
        var map = AgentLayout.Read(source.Save(), ids, ids[4]);
        Assert.Equal(5, map.CurrentDesktop);
        Assert.Equal(-1, map.Find(ids[3])!.Offset);
        Assert.Equal(0, map.Find(ids[4])!.Offset);
        Assert.Equal(3, map.Find(ids[4])!.Up);
        Assert.Equal(5, map.Find(ids[0])!.Down);
        Assert.Equal(ids[3], source.Lanes[2].Current);
    }

    [Fact]
    public void RenumberingDoesNotMoveAWindowToADifferentCell()
    {
        var map = AgentLayout.Read(Map().Save(), ids.Reverse().ToArray(), ids[0]);
        Assert.Equal(1, map.Find(ids[3])!.Right);
        Assert.Equal(3, map.Find(ids[4])!.Row);
        Assert.Equal(5, map.CurrentDesktop);
    }

    [Fact]
    public void EmptyDesktopPrefersOurLaneAndNeverOffersTheCurrentOne()
    {
        var map = AgentLayout.Read(Map().Save(), ids, ids[0]);
        Assert.Equal(ids[2], map.EmptyDesktop(new HashSet<int>()));
        Assert.Equal(ids[3], map.EmptyDesktop(new HashSet<int> { 2, 3 }));
        Assert.Null(map.EmptyDesktop(new HashSet<int> { 2, 3, 4, 5 }));
    }

    [Fact]
    public void NoInventedDestinationsWhileWindowsOrLanesIsUpdating()
    {
        var map = Map();
        void Bad(IEnumerable<Guid> desktops, Guid current) =>
            Assert.Throws<InvalidDataException>(() => AgentLayout.Read(map.Save(), desktops.ToArray(), current));
        Bad(ids.Take(4), ids[0]);
        Bad(ids.Append(Guid.NewGuid()), ids[0]);
        Bad(ids, Guid.NewGuid());
        Bad(ids.Append(ids[1]), ids[0]);
        map.Lanes[1].Desktops[0] = ids[1];
        Bad(ids, ids[0]);
        map.Lanes.Clear();
        Bad(ids, ids[0]);
    }
}
