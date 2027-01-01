using Lanes.Core;
using Vortice.Direct2D1;

namespace Lanes;

// The cursors of agents at work, in the overview: on the picture of the desktop each works on,
// and, live, on its window among the ones spread out.
sealed partial class Engine
{
    sealed class AgentMark
    {
        public AgentCursor? Cursor;
        public Guid Desktop;
        public ID2D1Bitmap1? Picture;
        // The middle of the cursor on the screen, as drawn: it glides there between two looks.
        public double X, Y, ToX, ToY;
        public float Alpha;
        public bool Gone;
    }

    // The driver's window in the overlay, the part of it over one window of the page.
    sealed class AgentPicture
    {
        public Thumbnail Thumb = null!, Over = null!;
        public Native.RECT Frame, LayerBounds;
        public bool Placed;
    }

    static bool AtRest(OverviewState o) => o.Idle && o.Scroll == null && o.App == null;

    // Looks for the cursors ten times a second while there are any, and moves them on. Only with
    // the overview open and at rest: taking the picture must not cost a gesture its frames.
    void StepAgents(OverviewState o, double now)
    {
        if (AtRest(o) && !o.AgentsLooking && now - o.AgentsAt >= (o.Agents.Count > 0 ? 0.1 : 0.4))
        {
            o.AgentsLooking = true;
            o.AgentsAt = now;
            Task.Run(AgentWindows.Look).ContinueWith(t => Post(() =>
            {
                o.AgentsLooking = false;
                if (_overview != o || !AtRest(o)) return;
                if (t.Status == TaskStatus.RanToCompletion) Seen(o, t.Result);
                else Log.Write($"agents' cursors: {t.Exception?.InnerException?.Message}");
            }));
        }
        double dt = Math.Clamp(now - o.AgentsStep, 0, 0.1), k = 1 - Math.Exp(-dt / 0.07);
        o.AgentsStep = now;
        o.AgentsMoving = false;
        for (int i = o.Agents.Count - 1; i >= 0; i--)
        {
            var m = o.Agents[i];
            if (Math.Abs(m.ToX - m.X) + Math.Abs(m.ToY - m.Y) > 1 || m.Alpha != (m.Gone ? 0 : 1)) o.AgentsMoving = true;
            m.X += (m.ToX - m.X) * k;
            m.Y += (m.ToY - m.Y) * k;
            m.Alpha = Math.Clamp(m.Alpha + (float)(dt / 0.15) * (m.Gone ? -1 : 1), 0, 1);
            if (!m.Gone || m.Alpha > 0) continue;
            DropAgent(m);
            o.Agents.RemoveAt(i);
            _redraw = true;
        }
    }

    void Seen(OverviewState o, List<AgentCursor> cursors)
    {
        var left = o.Agents.Where(m => !m.Gone).ToList();
        foreach (var c in cursors)
        {
            var desktop = Desktops.WindowDesktop(c.Window);
            if (desktop == Guid.Empty) desktop = _current;
            double x = (c.At.Left + c.At.Right) / 2.0, y = (c.At.Top + c.At.Bottom) / 2.0;
            var m = left.Where(a => a.Cursor?.Layer == c.Layer && a.Cursor.Window == c.Window)
                .MinBy(a => Math.Abs(a.ToX - x) + Math.Abs(a.ToY - y));
            if (m != null) left.Remove(m);
            else
            {
                o.Agents.Add(m = new AgentMark { Desktop = desktop, X = x, Y = y });
                Log.Write($"overview: an agent works on desktop {Desktops.IndexOf(desktop) + 1}, in {AppWindows.AppName(c.Window)}");
            }
            bool same = m.Cursor is { } had && had.At.Width == c.At.Width && had.Picture.AsSpan().SequenceEqual(c.Picture);
            if (m.Desktop != desktop || m.Cursor == null || !m.Cursor.Frame.Equals(c.Frame) ||
                !m.Cursor.LayerBounds.Equals(c.LayerBounds)) _redraw = true;
            m.Desktop = desktop;
            (m.Cursor, m.ToX, m.ToY) = (c, x, y);
            if (same) continue;
            using var pixels = new Pixels(c.At.Width, c.At.Height, opaque: false);
            unsafe { c.Picture.CopyTo(new Span<uint>((void*)pixels.Data, c.Picture.Length)); }
            m.Picture = _gfx.UpdateOrCreate(m.Picture, pixels, new Native.RECT(0, 0, pixels.Width, pixels.Height));
            _redraw = true;
        }
        foreach (var m in left) m.Gone = true;
        if (left.Count > 0) _redraw = true;
    }

    // On a desktop's small picture: where it is there, but nearly its own size, to be seen.
    void DrawAgents(Guid desktop, float x, float y, float w, float h, float alpha)
    {
        if (_overview is not { } o) return;
        var screen = _overlay.Monitor;
        foreach (var m in o.Agents)
        {
            if (m.Desktop != desktop || m.Picture == null || m.Cursor == null) continue;
            double u = (m.X - screen.Left) / screen.Width, v = (m.Y - screen.Top) / screen.Height;
            if (u < 0 || u > 1 || v < 0 || v > 1) continue;
            float pw = m.Cursor.At.Width * 0.8f, ph = m.Cursor.At.Height * 0.8f;
            _gfx.Image(m.Picture, x + (float)u * w - pw / 2, y + (float)v * h - ph / 2, pw, ph, alpha * m.Alpha);
        }
    }

    // On the window the agent works in, drawn in `b`: the driver's own picture, live.
    void PlaceAgent(OverviewState o, Page page, int i, Box b, float opacity, float clip)
    {
        var window = page.Windows[i];
        var m = o.Agents.Find(a => !a.Gone && a.Cursor?.Window == window.Handle);
        if (m?.Cursor is not { } c) return;
        // Over the window's picture: registered after it, and again whenever that one is or the
        // window has moved.
        if (o.AgentPictures.TryGetValue(window.Handle, out var p) && (p.Over != page.Thumbs[i] ||
            p.Thumb.Window != c.Layer || !p.Frame.Equals(c.Frame) || !p.LayerBounds.Equals(c.LayerBounds)))
        {
            p.Thumb.Dispose();
            p = null;
        }
        if (p == null)
            o.AgentPictures[window.Handle] = p = new AgentPicture { Thumb = new Thumbnail(_overlay.Handle, c.Layer, c.Frame),
                Over = page.Thumbs[i], Frame = c.Frame, LayerBounds = c.LayerBounds };
        p.Thumb.Place((float)b.X, (float)b.Y, (float)b.W, (float)b.H, opacity * m.Alpha, clip);
        p.Placed = true;
    }

    // After a frame: the ones whose window is not on it, or whose agent has gone, go.
    static void TidyAgents(OverviewState o)
    {
        foreach (var (window, p) in o.AgentPictures.ToList())
        {
            if (!p.Placed) { p.Thumb.Dispose(); o.AgentPictures.Remove(window); }
            p.Placed = false;
        }
    }

    void DropAgent(AgentMark m)
    {
        m.Picture?.Dispose();
        _gfx?.MarkFreed();
    }

    void DropAgents(OverviewState o)
    {
        foreach (var m in o.Agents) DropAgent(m);
        o.Agents.Clear();
        foreach (var p in o.AgentPictures.Values) p.Thumb.Dispose();
        o.AgentPictures.Clear();
    }
}
