using Lanes.Core;
using Xunit;

public class AgentCursorsTests
{
    const int W = 400, H = 300;

    [Fact]
    public void The_cursor_tracks_a_drag_across_monitors_until_the_next_action()
    {
        Assert.Equal((-3200, 100), AgentCursors.LayerOrigin(-1920, -40, 100, 10, -1180, 150));
        Assert.Equal((-1920, -40), AgentCursors.LayerOrigin(-1920, -40, -1180, 150, -1180, 150));
    }

    [Theory]
    [InlineData(true, false, false, false, true)]
    [InlineData(true, false, true, false, false)]
    [InlineData(true, false, true, true, true)]
    [InlineData(false, false, false, true, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, true, false)]
    public void A_cursor_stays_with_its_window(bool visible, bool minimized, bool cloaked, bool overview, bool shown) =>
        Assert.Equal(shown, AgentCursors.ShowLayer(visible, minimized, cloaked, overview));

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

    // The name is centred under the arrow, or pushed aside by the screen's edge.
    [Theory]
    [InlineData(100, 32, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(374, 240, 1)]
    [InlineData(200, 100, 1.5)]
    public void The_name_under_an_arrow_does_not_move_it(int x, int name, double scale)
    {
        int S(int v) => (int)(v * scale);
        var p = Picture((x, 100, S(24), S(30), 0xFFFF8A3D), (name, 100 + S(32), 160, S(28), 0xFFC06020));
        Assert.Equal(new PixelRect(x, 100, S(24), S(30)), Assert.Single(AgentCursors.Find(p, W, scale)));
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
