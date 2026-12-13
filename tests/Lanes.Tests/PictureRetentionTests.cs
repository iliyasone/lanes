using Lanes.Core;
using Xunit;

namespace Lanes.Tests;

public class PictureRetentionTests
{
    [Fact]
    public void GpuToEvict_KeepsOnlyCurrentAndImmediateNeighborsWhenActive()
    {
        Guid top = Guid.NewGuid(), d1 = Guid.NewGuid(), d2 = Guid.NewGuid(), d3 = Guid.NewGuid(), d4 = Guid.NewGuid(), bot = Guid.NewGuid();
        var map = LaneMap.Fresh(new[] { d1, d2, d3, d4 }, d2);
        map.Add(top, 0);
        map.Add(bot, 2);

        var cached = new[] { top, d1, d2, d3, d4, bot };
        var evict = PictureRetention.GpuToEvict(cached, map, d2, idleExpired: false);

        Assert.Equal(new[] { d4 }, evict);
    }

    [Fact]
    public void GpuToEvict_DropsEverythingWhenIdleExpired()
    {
        Guid d1 = Guid.NewGuid(), d2 = Guid.NewGuid();
        var map = LaneMap.Fresh(new[] { d1, d2 }, d1);

        var evict = PictureRetention.GpuToEvict(new[] { d1, d2 }, map, d1, idleExpired: true);

        Assert.Equal(2, evict.Count);
    }

    [Fact]
    public void UnusedKeys_FindsUnreferencedWallpaperKeysCaseInsensitively()
    {
        var unused = PictureRetention.UnusedKeys(
            new[] { @"C:\Wall\A.jpg", @"C:\Wall\B.jpg", "" },
            new[] { @"c:\wall\a.jpg" });

        Assert.Equal(new[] { @"C:\Wall\B.jpg", "" }, unused);
    }
}
