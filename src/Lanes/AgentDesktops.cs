using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// Runs in the MCP process. Never calls the animation thread, activates a window,
// or writes a row back to disk. The window IDs are the HWNDs Cua returns.
static class AgentDesktops
{
    static bool _ready;
    static readonly string FileName = Path.Combine(Log.Dir, "lanes.json");

    public static AgentLayout Read()
    {
        if (!_ready && !(_ready = Desktops.Load(quiet: true)))
            throw new InvalidOperationException("Windows virtual desktops are unavailable.");
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var ids = Desktops.All();
                var current = Desktops.Current;
                using var file = new FileStream(FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                var layout = AgentLayout.Read(reader.ReadToEnd(), ids, current);
                if (current == Desktops.Current && ids.SequenceEqual(Desktops.All())) return layout;
                throw new InvalidDataException("Desktops changed while reading.");
            }
            catch (Exception e) when (attempt < 2 && e is IOException or System.Text.Json.JsonException or InvalidDataException)
            {
                Thread.Sleep(35); // A swipe may be saving lanes.json.
            }
        }
    }

    public static object Layout(bool includeTitles, string? app)
    {
        var layout = Read();
        var windows = new List<object>();
        var occupied = new HashSet<int>();
        var foreground = GetAncestor(GetForegroundWindow(), GA_ROOTOWNER);
        foreach (var hwnd in AppWindows.All().AsEnumerable().Reverse())
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            var desk = layout.Find(Desktops.WindowDesktop(hwnd));
            bool pinned = Desktops.IsPinned(hwnd);
            if (!IsWindow(hwnd) || GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != pid) continue;
            bool minimized = IsIconic(hwnd);
            bool front = !pinned && !minimized && desk != null && occupied.Add(desk.Number);
            string process = Path.GetFileNameWithoutExtension(QueryProcessInfo(pid).Path) ?? "";
            if (process.Length == 0) process = AppWindows.AppName(hwnd);
            if (!string.IsNullOrEmpty(app) && !process.Contains(app, StringComparison.OrdinalIgnoreCase)) continue;
            windows.Add(new
            {
                window_id = hwnd.ToInt64(), pid, app = process,
                desktop = pinned ? null : desk?.Number, pinned,
                foreground = GetAncestor(hwnd, GA_ROOTOWNER) == foreground, minimized, front_on_desktop = front,
                busy = BackgroundWindow.IsHeld(hwnd) || !IsWindowEnabled(hwnd),
                title = includeTitles ? WindowText(hwnd) : null
            });
        }
        if (Desktops.Current != layout.Rows.SelectMany(r => r).Single(d => d.Number == layout.CurrentDesktop).Id)
            throw new InvalidOperationException("Desktop changed. Read the map again.");
        return new
        {
            layout.CurrentDesktop,
            empty_desktop_id = layout.EmptyDesktop(occupied),
            background_apps = AgentLaunch.Names(),
            rows = layout.Rows.Select(row => row.Select(d =>
                new { d.Number, d.Id, name = Desktops.Name(d.Id), d.Offset, d.Left, d.Right, d.Up, d.Down })),
            windows
        };
    }

    public static void Verify(IntPtr hwnd, uint pid, Guid source)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd) || !IsWindowVisible(hwnd)
            || GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != pid
            || !AppWindows.IsAppKind(hwnd) || Desktops.WindowDesktop(hwnd) != source)
            throw new InvalidOperationException("The target window changed. Read the map again.");
        if (!IsWindowEnabled(hwnd) || GetAncestor(hwnd, GA_ROOTOWNER) == GetAncestor(GetForegroundWindow(), GA_ROOTOWNER)
            || BackgroundWindow.IsHeld(hwnd) || !Desktops.CanMove(hwnd))
            throw new InvalidOperationException("The window is active, busy, pinned or unavailable.");
    }

    public static object Move(IntPtr hwnd, uint pid, Guid source, Guid destination) => BackgroundWindow.Exclusive(hwnd, () =>
    {
        var layout = Read();
        if (layout.Find(source) == null || layout.Find(destination) is not { } to)
            throw new InvalidOperationException("Desktop no longer exists.");
        Verify(hwnd, pid, source);
        if (source != destination) Desktops.MoveWindow(hwnd, destination);
        for (int i = 0; i < 12 && Desktops.WindowDesktop(hwnd) != destination; i++) Thread.Sleep(25);
        if (Desktops.WindowDesktop(hwnd) != destination || GetWindowThreadProcessId(hwnd, out uint owner) == 0 || owner != pid)
            throw new InvalidOperationException("Could not verify the move. Read the map again before retrying.");
        return Place(hwnd, pid, to);
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, int cmd);

    // A window can be in front of its neighbors on a hidden desktop without
    // becoming the foreground window. Never restack the user's current desktop.
    internal static object Place(IntPtr h, uint pid, AgentDesktop to)
    {
        IntPtr First() => AppWindows.All().LastOrDefault(w => !IsIconic(w) && Desktops.WindowDesktop(w) == to.Id
            && !Desktops.IsPinned(w));
        bool Hidden() => !IsIconic(h) && !Desktops.OnCurrent(h) && Desktops.Current != to.Id &&
            Desktops.WindowDesktop(h) == to.Id && CloakedByShell(h);
        if (!IsIconic(h) && Desktops.Current != to.Id)
        {
            for (int i = 0; i < 12 && !Hidden() && Desktops.Current != to.Id; i++) Thread.Sleep(25);
            // Explorer may still insert a newly cloaked window into the
            // destination stack. Check again after that first composition.
            for (int attempt = 0; attempt < 3 && Hidden(); attempt++)
            {
                if (attempt > 0) Thread.Sleep(50);
                var first = First();
                if (first == h && attempt > 0) break;
                if (first == h || first == IntPtr.Zero) continue;
                // HWND_TOP can leave a cloaked window below its neighbor.
                // Insert at that exact boundary, even when the previous
                // window is the last topmost window. Never request TOPMOST.
                Verify(h, pid, to.Id);
                if (!Hidden() || (GetWindowLongPtr(first, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0) break;
                var after = GetWindow(first, 3 /* GW_HWNDPREV */);
                if (after == h || after != IntPtr.Zero && GetWindow(after, 2 /* GW_HWNDNEXT */) != first) continue;
                const uint noOwnerZOrder = 0x0200, async = 0x4000;
                if (!SetWindowPos(h, after, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | noOwnerZOrder | async)) break;
                if (attempt == 2) Thread.Sleep(50);
            }
        }
        bool front = First() == h;
        if (GetWindowThreadProcessId(h, out uint owner) == 0 || owner != pid || Desktops.WindowDesktop(h) != to.Id)
            throw new InvalidOperationException("The window changed. Check lanes_layout before retrying.");
        return new { window_id = h.ToInt64(), pid, desktop = to.Number, desktop_id = to.Id, front_on_desktop = front };
    }
}
