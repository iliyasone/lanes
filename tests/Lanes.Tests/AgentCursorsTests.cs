using Lanes.Core;
using Xunit;

public class AgentCursorsTests
{
    const int W = 400, H = 300;

    static uint[] Picture(params (int X, int Y, int W, int H, uint Colour)[] blocks)
    {
        // Black and opaque, as Windows hands an empty window over.
        var p = Enumerable.Repeat(0xFF000000u, W * H).ToArray();
        foreach (var b in blocks)
            for (int y = b.Y; y < b.Y + b.H; y++)
                for (int x = b.X; x < b.X + b.W; x++) p[y * W + x] = b.Colour;
        return p;
    }

    [Fact]
    public void An_empty_window_has_no_cursor() => Assert.Empty(AgentCursors.Find(Picture(), W));

    [Fact]
    public void The_faint_end_of_the_glow_is_left_out()
    {
        var p = Picture((90, 90, 40, 40, 0xFF050403), (95, 97, 24, 28, 0xFFFF8A3D));
        Assert.Equal(new PixelRect(95, 97, 24, 28), Assert.Single(AgentCursors.Find(p, W)));
    }

    [Fact]
    public void An_arrow_and_the_name_beside_it_are_one_cursor()
    {
        var p = Picture((100, 100, 24, 28, 0xFFFF8A3D), (140, 130, 90, 20, 0xFFFFFFFF));
        Assert.Equal(new PixelRect(100, 100, 130, 50), Assert.Single(AgentCursors.Find(p, W)));
    }

    [Fact]
    public void Two_agents_are_two_cursors()
    {
        var p = Picture((10, 20, 24, 28, 0xFFFF8A3D), (376, 272, 24, 28, 0xFFB284FF));
        Assert.Equal(new[] { new PixelRect(10, 20, 24, 28), new PixelRect(376, 272, 24, 28) }, AgentCursors.Find(p, W));
    }

    [Fact]
    public void Cut_out_it_is_solid_where_bright_and_see_through_in_its_glow()
    {
        var p = Picture((10, 10, 1, 1, 0xFFFF8A3D), (11, 10, 1, 1, 0xFF402210));
        Assert.Equal(new[] { 0xFFFF8A3Du, 0x40402210u, 0u }, AgentCursors.Cut(p, W, new PixelRect(10, 10, 3, 1)));
    }
}
