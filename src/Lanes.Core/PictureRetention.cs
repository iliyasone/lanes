namespace Lanes.Core;

// Decides which full-screen desktop pictures stay warm on the GPU and which deduplicated
// wallpaper/desktop assets can be freed, so memory stays bounded even with many desktops.
public static class PictureRetention
{
    public static HashSet<Guid> HotDesktops(LaneMap lanes, Guid current)
    {
        var hot = new HashSet<Guid>();
        if (current == Guid.Empty) return hot;
        hot.Add(current);
        if (lanes.Neighbor(current, Direction.Left) is Guid l) hot.Add(l);
        if (lanes.Neighbor(current, Direction.Right) is Guid r) hot.Add(r);
        if (lanes.Neighbor(current, Direction.Up) is Guid u) hot.Add(u);
        if (lanes.Neighbor(current, Direction.Down) is Guid d) hot.Add(d);
        return hot;
    }

    public static List<Guid> GpuToEvict(IEnumerable<Guid> cached, LaneMap lanes, Guid current, bool idleExpired)
    {
        if (idleExpired) return cached.ToList();
        var hot = HotDesktops(lanes, current);
        var drop = new List<Guid>();
        foreach (var id in cached)
            if (!hot.Contains(id)) drop.Add(id);
        return drop;
    }

    public static List<string> UnusedKeys(IEnumerable<string> assetKeys, IEnumerable<string> referencedKeys)
    {
        var used = new HashSet<string>(referencedKeys, StringComparer.OrdinalIgnoreCase);
        var drop = new List<string>();
        foreach (var key in assetKeys)
            if (!used.Contains(key)) drop.Add(key);
        return drop;
    }
}
