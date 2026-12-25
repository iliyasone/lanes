using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// A cursor of an agent at work: where it is on the screen, the window it works in and that
// window's place, the driver's window it is drawn in, and its picture.
sealed record AgentCursor(RECT At, IntPtr Window, RECT Frame, IntPtr Layer, uint[] Picture);

// Agents that work in windows through Cua Driver do it with a cursor of their own, drawn in one
// see-through window over the whole screen. The driver tells other programs nothing about it,
// but keeps that window right over the one the agent works in, whatever desktop that is on.
static class AgentWindows
{
    public const string Class = "Cua.AgentCursorOverlay";
    const int GW_HWNDNEXT = 2;
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, int cmd);

    // Takes about 25 ms on a 1080p screen while a driver runs: not for the engine thread.
    public static List<AgentCursor> Look()
    {
        var list = new List<AgentCursor>();
        for (IntPtr layer = IntPtr.Zero; (layer = FindWindowEx(IntPtr.Zero, layer, Class, null)) != IntPtr.Zero;)
        {
            if (!IsWindowVisible(layer) || !GetWindowRect(layer, out var r)) continue;
            IntPtr from = layer;
            double scale = Math.Max(96, GetDpiForWindow(layer)) / 96.0;
            Capture.OnBlack(layer, r.Width, r.Height, (pixels, width) =>
            {
                foreach (var c in AgentCursors.Find(pixels, width, scale))
                {
                    var at = new RECT(r.Left + c.X, r.Top + c.Y, r.Left + c.X + c.W, r.Top + c.Y + c.H);
                    if (Under(from, (at.Left + at.Right) / 2, (at.Top + at.Bottom) / 2) is var (window, frame))
                        list.Add(new AgentCursor(at, window, frame, from, AgentCursors.Cut(pixels, width, c)));
                }
            });
        }
        return list;
    }

    // The first app window under the driver's one with this point in it.
    static (IntPtr Window, RECT Frame)? Under(IntPtr layer, int x, int y)
    {
        for (IntPtr h = GetWindow(layer, GW_HWNDNEXT); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
        {
            if (!IsWindowVisible(h) || IsIconic(h) || !AppWindows.IsAppKind(h) || Cloaked(h) && !CloakedByShell(h)) continue;
            var f = Frame(h);
            if (x >= f.Left && x < f.Right && y >= f.Top && y < f.Bottom) return (h, f);
        }
        return null;
    }
}
