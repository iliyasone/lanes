using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// A cursor of an agent at work: where it is on the screen, the window it works in and that
// window's place, the driver's window it is drawn in, and its picture.
sealed record AgentCursor(RECT At, IntPtr Window, RECT Frame, IntPtr Layer, RECT LayerBounds, uint[] Picture);

// Agents that work in windows through Cua Driver do it with a cursor of their own, drawn in one
// see-through window over the whole screen. The adapter marks it with its exact target.
static class AgentWindows
{
    public const string Class = "Cua.AgentCursorOverlay";
    const string Target = "Lanes.AgentWindow", Owner = "Lanes.AgentPid";
    const int GW_HWNDNEXT = 2;
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetProp(IntPtr h, string key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetProp(IntPtr h, string key, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr RemoveProp(IntPtr h, string key);

    public static void Bind(IntPtr layer, IntPtr window, uint pid)
    {
        if (GetProp(layer, Target) == window && GetProp(layer, Owner) == (IntPtr)pid) return;
        if (window == IntPtr.Zero)
        {
            RemoveProp(layer, Target);
            RemoveProp(layer, Owner);
            return;
        }
        SetProp(layer, Owner, (IntPtr)pid);
        SetProp(layer, Target, window);
    }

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
                    if (Under(from, at) is var (window, frame))
                        list.Add(new AgentCursor(at, window, frame, from, r, AgentCursors.Cut(pixels, width, c)));
                }
            });
        }
        return list;
    }

    static (IntPtr Window, RECT Frame)? Under(IntPtr layer, RECT arrow)
    {
        var target = GetProp(layer, Target);
        var owner = GetProp(layer, Owner);
        if (target != IntPtr.Zero || owner != IntPtr.Zero)
        {
            if (GetWindowThreadProcessId(target, out uint pid) == 0 || (IntPtr)pid != owner ||
                !IsWindowVisible(target) || IsIconic(target) || !AppWindows.IsAppKind(target)) return null;
            return (target, Frame(target));
        }
        // Standalone drivers have no marker. Look for an app under the arrow.
        for (IntPtr h = GetWindow(layer, GW_HWNDNEXT); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
        {
            if (!IsWindowVisible(h) || IsIconic(h) || !AppWindows.IsAppKind(h) || Cloaked(h) && !CloakedByShell(h)) continue;
            var f = Frame(h);
            if (arrow.Right > f.Left && arrow.Left < f.Right && arrow.Bottom > f.Top && arrow.Top < f.Bottom) return (h, f);
        }
        return null;
    }
}
