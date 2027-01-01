namespace Lanes.Core;

// Finds the cursors of agents in a picture of the see-through window their driver draws them in.
// Windows hands that picture over on black, without how see-through each pixel is.
public static class AgentCursors
{
    // Cua paints in screen coordinates. Offset the layer by the displacement
    // since the last input, never by successive (possibly coalesced) moves.
    public static (int Left, int Top) LayerOrigin(int screenLeft, int screenTop,
        int atInputX, int atInputY, int nowX, int nowY) =>
        (screenLeft + nowX - atInputX, screenTop + nowY - atInputY);

    // A cloaked window can still supply its picture to the overview.
    public static bool ShowLayer(bool visible, bool minimized, bool cloaked, bool behindLanes) =>
        visible && !minimized && (!cloaked || behindLanes);

    // Parts of one cursor (its arrow, the name beside it) lie within two cells of each other.
    const int Cell = 20;
    // Darker than this is the end of a cursor's soft glow; at least this light, the cursor itself.
    const uint Faint = 10, Bright = 64;
    // An arrow with its glow is never this tall; the driver writes the agent's name right under
    // the arrow, from this far below its top (both at 100% scaling).
    const double Tallest = 44, NameFrom = 30;

    static uint Light(uint c) => Math.Max(c & 0xFF, Math.Max((c >> 8) & 0xFF, (c >> 16) & 0xFF));

    // Where the cursors' arrows are in the picture, `width` pixels to a row, on a screen scaled by
    // `scale`; empty when none shows. The name under an arrow, much wider than it, is left out:
    // the arrow alone says where the agent works.
    public static List<PixelRect> Find(ReadOnlySpan<uint> picture, int width, double scale = 1)
    {
        var found = new List<PixelRect>();
        if (width <= 0) return found;
        int height = picture.Length / width, cols = (width + Cell - 1) / Cell, rows = (height + Cell - 1) / Cell;
        // What is lit in each cell: left, top, right and bottom; right is 0 in a dark one.
        var cells = new (int L, int T, int R, int B)[cols * rows];
        for (int y = 0; y < height; y++)
        {
            var row = picture.Slice(y * width, width);
            for (int x = 0; x < width; x++)
            {
                if ((row[x] & 0xFFFFFF) == 0 || Light(row[x]) < Faint) continue;
                ref var c = ref cells[y / Cell * cols + x / Cell];
                c = c.R == 0 ? (x, y, x + 1, y + 1) : (Math.Min(c.L, x), c.T, Math.Max(c.R, x + 1), y + 1);
            }
        }
        var next = new Stack<int>();
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i].R == 0) continue;
            var all = cells[i];
            cells[i] = default;
            next.Push(i);
            while (next.TryPop(out int at))
            {
                int cx = at % cols, cy = at / cols;
                for (int ny = Math.Max(0, cy - 2); ny <= Math.Min(rows - 1, cy + 2); ny++)
                    for (int nx = Math.Max(0, cx - 2); nx <= Math.Min(cols - 1, cx + 2); nx++)
                    {
                        int n = ny * cols + nx;
                        var c = cells[n];
                        if (c.R == 0) continue;
                        all = (Math.Min(all.L, c.L), Math.Min(all.T, c.T), Math.Max(all.R, c.R), Math.Max(all.B, c.B));
                        cells[n] = default;
                        next.Push(n);
                    }
            }
            if (all.B - all.T > Tallest * scale) all = Arrow(picture, width, all, (int)(NameFrom * scale));
            found.Add(new PixelRect(all.L, all.T, all.R - all.L, all.B - all.T));
        }
        return found;
    }

    // The arrow at the top of a cursor with a name under it.
    static (int L, int T, int R, int B) Arrow(ReadOnlySpan<uint> picture, int width, (int L, int T, int R, int B) all, int tall)
    {
        int l = all.R, r = all.L, b = Math.Min(all.B, all.T + tall);
        for (int y = all.T; y < b; y++)
            for (int x = all.L; x < all.R; x++)
                if (Light(picture[y * width + x]) >= Bright) { l = Math.Min(l, x); r = Math.Max(r, x + 1); }
        return l < r ? (l, all.T, r, b) : all;
    }

    // One cursor cut out of the picture, see-through again (premultiplied). Its colours are
    // bright (one channel full), so on black each pixel is as light as it is solid.
    public static uint[] Cut(ReadOnlySpan<uint> picture, int width, PixelRect at)
    {
        var cut = new uint[at.W * at.H];
        for (int y = 0; y < at.H; y++)
            for (int x = 0; x < at.W; x++)
            {
                uint c = picture[(at.Y + y) * width + at.X + x] & 0xFFFFFF;
                cut[y * at.W + x] = Light(c) << 24 | c;
            }
        return cut;
    }
}
