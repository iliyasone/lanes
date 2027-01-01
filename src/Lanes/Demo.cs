using System.Drawing;
using System.Runtime.InteropServices;
using Lanes.Core;

namespace Lanes;

// "Lanes.exe --demo <folder>": sets up desktops with sample windows, then performs the swipes
// with made-up touchpad reports and saves screenshots along the way. For machines without a
// touchpad, such as the CI runner; never run on a machine someone is using.
static class Demo
{
    // Finger travel that moves the picture by a whole screen.
    static readonly double FullSwipe = new Tuning().FullSwipe;

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    public static async Task Run(Engine engine, string dir)
    {
        try
        {
            timeBeginPeriod(1);
            Directory.CreateDirectory(dir);
            for (int i = 0; i < 100 && !engine.Ready; i++) await Task.Delay(100);
            if (!engine.Ready) throw new Exception("engine not ready");
            await Task.Delay(1500);

            // Main gets a second desktop; then each desktop gets a window to recognise it by.
            var lanes = await engine.Ask(() => engine.AddDesktop(1));
            Guid top = lanes.Lanes[0].Desktops[0], editor = lanes.Lanes[1].Desktops[0],
                research = lanes.Lanes[1].Desktops[1], agent = lanes.Lanes[2].Desktops[0];
            Open("Messages", Color.FromArgb(0x17, 0x21, 0x2B), Color.FromArgb(0x2A, 0xAB, 0xEE), new Rectangle(150, 60, 1200, 700), top);
            Open("Editor", Color.FromArgb(0x1E, 0x1E, 0x1E), Color.FromArgb(0x56, 0x9C, 0xD6), new Rectangle(60, 40, 1000, 640), editor);
            Open("Notes", Color.FromArgb(0x1F, 0x1F, 0x1F), Color.FromArgb(0xF2, 0xC9, 0x4C), new Rectangle(1100, 80, 380, 320), editor);
            Open("Terminal", Color.FromArgb(0x0C, 0x0C, 0x0C), Color.FromArgb(0x3F, 0xB9, 0x50), new Rectangle(880, 440, 560, 320), editor);
            Open("Research", Color.FromArgb(0xF3, 0xF3, 0xF3), Color.FromArgb(0x3B, 0x5B, 0xDB), new Rectangle(120, 40, 900, 720), research);
            Open("Agent", Color.FromArgb(0x15, 0x15, 0x15), Color.FromArgb(0xB0, 0x8C, 0xFF), new Rectangle(90, 40, 1300, 720), agent);
            await Task.Delay(800);
            foreach (var d in new[] { top, research, agent, editor })
            {
                Desktops.Switch(d);
                // Windows' own "Desktop N" pill stays a while; the picture is taken after it.
                await Task.Delay(3000);
                engine.Snapshot();
                await Task.Delay(400);
            }

            // A human step, requested from another desktop. Use the same
            // window checks and registered message as an external MCP client.
            var handoff = Application.OpenForms.Cast<Form>().First(f => f.Text == "Research").Handle;
            var target = new AttentionTarget(handoff, (uint)Environment.ProcessId, research);
            await Task.Run(() => target.Show(AgentAttention.Create("Review the launch brief", "Sign in to open the shared document.")));
            await Task.Delay(500);
            if (Desktops.Current != research || GetForegroundWindow() != handoff)
                throw new Exception("agent handoff did not land on the requested window");
            engine.Screenshot(Path.Combine(dir, "agent-attention.png"));
            Log.Write("agent handoff verified");

            // Windows' own pill right after a switch, then Lanes' copy of it during a swipe:
            // both say the same, in the same place, and the log compares them.
            await Task.Delay(2800);
            Desktops.Switch(editor);
            await Task.Delay(350);
            engine.Screenshot(Path.Combine(dir, "pill-windows.png"));
            await Task.Delay(3200);
            await Swipe(engine, 4, -1, 0, FullSwipe * 0.15, hold: async () => { engine.Screenshot(Path.Combine(dir, "pill-lanes.png")); await Task.Delay(400); });
            await Task.Delay(1500);
            ComparePills(dir);

            // Four fingers down, held at about 40%: the Top lane comes down; then on and let go.
            var rec = new Recorder();
            rec.Start();
            await Swipe(engine, 4, 0, 1, FullSwipe * 0.42, hold: async () => { engine.Screenshot(Path.Combine(dir, "1-vertical-swipe.png")); await Task.Delay(600); }, release: false);
            await Swipe(engine, 4, 0, 1, FullSwipe * 0.8, continueFrom: FullSwipe * 0.42);
            await Task.Delay(1500);
            // Back down to Main with four fingers up, a short flick.
            await Swipe(engine, 4, 0, -1, FullSwipe * 0.3, speed: 1.6);
            await Task.Delay(1500);
            // Four fingers left in Main: Editor to Research, held at about 60%, then let go there.
            await Swipe(engine, 4, -1, 0, FullSwipe * 0.58, hold: async () => { engine.Screenshot(Path.Combine(dir, "2-horizontal-swipe.png")); await Task.Delay(600); });
            await Task.Delay(1500);
            rec.Stop(dir, "frames-switch");
            // Right, past the end of the lane... first back to Editor, then once more into the stretch.
            await Swipe(engine, 4, 1, 0, FullSwipe * 0.8, earlyShot: Path.Combine(dir, "7-switch-early.png"));
            await Task.Delay(1500);
            await Swipe(engine, 4, 1, 0, FullSwipe * 0.5, hold: async () => { engine.Screenshot(Path.Combine(dir, "2b-end-of-lane.png")); await Task.Delay(300); });
            await Task.Delay(1500);

            // Three fingers up: the overview, held at 45%, then opened fully.
            rec = new Recorder();
            rec.Start();
            await Swipe(engine, 3, 0, -1, 0.28 * 0.45, earlyShot: Path.Combine(dir, "8-overview-early.png"), hold: async () => { engine.Screenshot(Path.Combine(dir, "3-overview-opening.png")); await Task.Delay(600); }, release: false);
            await Swipe(engine, 3, 0, -1, 0.28 * 0.7, continueFrom: 0.28 * 0.45);
            await Task.Delay(1200);
            engine.Screenshot(Path.Combine(dir, "4-overview-open.png"));

            // An agent at work on another desktop, then in a window of this one.
            using (var worker = new DemoAgent())
            {
                foreach (var (title, shot) in new[] { ("Agent", "4e-agent-cursor.png"), ("Editor", "4f-agent-here.png") })
                {
                    var form = Application.OpenForms.Cast<Form>().First(f => f.Text == title);
                    // On the other desktop at the window's bottom edge: only the tip is on the window.
                    int y = title == "Agent" ? Native.Frame(form.Handle).Bottom - 8 : form.Top + form.Height / 2;
                    worker.Work(form.Handle, new Point(form.Left + form.Width * 3 / 5, y));
                    await Task.Delay(1500);
                    engine.Screenshot(Path.Combine(dir, shot));
                    await Seen(shot, title == "Agent" ? agent : editor, title == "Editor" ? title : null);
                }
            }
            await Task.Delay(900);
            engine.Screenshot(Path.Combine(dir, "4g-agent-gone.png"));
            await Seen("4g-agent-gone.png", null, null);

            // The orange of the cursor is on the picture of this desktop and on this window, and
            // on no other.
            async Task Seen(string shot, Guid? desktop, string? window)
            {
                await Task.Delay(500);
                var (tiles, windows) = await engine.OverviewLayout();
                using var bmp = new Bitmap(Path.Combine(dir, shot));
                int Orange(Rectangle r)
                {
                    r.Intersect(new Rectangle(Point.Empty, bmp.Size));
                    int n = 0;
                    for (int y = r.Top; y < r.Bottom; y++)
                        for (int x = r.Left; x < r.Right; x++)
                            if (bmp.GetPixel(x, y) is var c && Math.Abs(c.R - 255) + Math.Abs(c.G - 138) + Math.Abs(c.B - 61) < 30) n++;
                    return n;
                }
                var on = tiles.Where(t => t.Kind == TileKind.Desktop).Select(t => (Is: Orange(t.Rect), Should: t.Desktop == desktop))
                    .Concat(windows.Select(w => (Is: Orange(w.Rect), Should: w.Title == window))).ToList();
                Log.Write($"agent's cursor in {shot}: {(on.All(x => x.Is > 20 == x.Should) && on.Count(x => x.Should) == (desktop == null ? 0 : 1) + (window == null ? 0 : 1) ? "where it works" : "WRONG")} ({string.Join(", ", on.Select(x => x.Is))} orange pixels)");
            }

            // The pointer over a window: its shadow grows and deepens, still right under it.
            var (_, shown) = await engine.OverviewLayout();
            var editorBox = shown.First(w => w.Title == "Editor").Rect;
            SetCursorPos(editorBox.Left + editorBox.Width / 2, editorBox.Top + editorBox.Height / 2);
            await Task.Delay(500);
            engine.Screenshot(Path.Combine(dir, "4a-hover.png"));
            // Notes dragged onto Terminal: Terminal goes to Notes' place already; let go, the
            // two change places and sizes on the desktop.
            var notesForm = Application.OpenForms.Cast<Form>().First(f => f.Text == "Notes");
            var terminalForm = Application.OpenForms.Cast<Form>().First(f => f.Text == "Terminal");
            string Frames() => $"Notes {notesForm.Bounds}, Terminal {terminalForm.Bounds}";
            Log.Write("before the swap: " + Frames());
            await PressAndPull(shown.First(w => w.Title == "Notes").Rect, 30);
            var terminalBox = shown.First(w => w.Title == "Terminal").Rect;
            await Glide(new Point(terminalBox.Left + terminalBox.Width / 2, terminalBox.Top + terminalBox.Height / 2));
            await Task.Delay(500);
            engine.Screenshot(Path.Combine(dir, "4b-swap-hold.png"));
            Release();
            await Task.Delay(900);
            engine.Screenshot(Path.Combine(dir, "4c-after-swap.png"));
            Log.Write("after the swap: " + Frames());
            await Task.Delay(600);

            // Four fingers inside the overview: to Research and held halfway, then up to the
            // top lane and back down, without leaving it.
            await Swipe(engine, 4, -1, 0, FullSwipe * 0.5, hold: async () => { engine.Screenshot(Path.Combine(dir, "9-overview-swipe.png")); await Task.Delay(500); }, release: false);
            await Swipe(engine, 4, -1, 0, FullSwipe * 0.8, continueFrom: FullSwipe * 0.5);
            await Task.Delay(1200);
            await Swipe(engine, 4, 0, 1, FullSwipe * 0.8);
            await Task.Delay(1200);
            await Swipe(engine, 4, 0, -1, FullSwipe * 0.8);
            await Task.Delay(1200);
            rec.Stop(dir, "frames-overview");
            engine.Screenshot(Path.Combine(dir, "10-overview-after-swipes.png"));
            Log.Write($"after the swipes in the overview: on {(Desktops.Current == research ? "Research" : "another desktop")}");

            // Drag the Agent desktop into the middle lane, between Editor and Research.
            var (tiles, _) = await engine.OverviewLayout();
            var agentTile = tiles.First(t => t.Desktop == agent).Rect;
            await PressAndPull(agentTile, 30);
            (tiles, _) = await engine.OverviewLayout();
            var ed = tiles.First(t => t.Desktop == editor).Rect;
            var re = tiles.First(t => t.Desktop == research).Rect;
            await Glide(new Point((ed.Right + re.Left) / 2, ed.Top + ed.Height / 2));
            engine.Screenshot(Path.Combine(dir, "11-drag-desktop.png"));
            await Task.Delay(400);
            Release();
            await Task.Delay(900);
            engine.Screenshot(Path.Combine(dir, "12-after-drag-desktop.png"));
            Log.Write("lanes now: " + await LanesNow(engine));

            // And back into a lane of its own, through "New lane".
            (tiles, _) = await engine.OverviewLayout();
            await PressAndPull(tiles.First(t => t.Desktop == agent).Rect, 30);
            (tiles, _) = await engine.OverviewLayout();
            var newLane = tiles.Last(t => t.Kind == TileKind.NewLane).Rect;
            await Glide(new Point(newLane.Left + newLane.Width / 2, newLane.Top + newLane.Height / 2));
            await Task.Delay(400);
            engine.Screenshot(Path.Combine(dir, "12a-drag-desktop-new-lane.png"));
            Release();
            await Task.Delay(900);
            Log.Write("lanes now: " + await LanesNow(engine));

            // Drag the Research window onto the place for a new desktop at the right end of the
            // top lane: a new desktop there.
            var (tiles2, windows) = await engine.OverviewLayout();
            var researchWindow = windows.First(w => w.Title == "Research").Rect;
            var researchHandle = Application.OpenForms.Cast<Form>().First(f => f.Text == "Research").Handle;
            await PressAndPull(researchWindow, 40);
            (tiles2, _) = await engine.OverviewLayout();
            // Held a moment by the gap between two desktops of a lane, it opens a place there;
            // moved on, the place closes.
            var pair = tiles2.Where(t => t.Kind == TileKind.Desktop).GroupBy(t => t.Lane).Select(g => g.OrderBy(t => t.Rect.X).ToList()).FirstOrDefault(r => r.Count >= 2);
            if (pair != null)
            {
                await Glide(new Point((pair[0].Rect.Right + pair[1].Rect.Left) / 2, pair[0].Rect.Top + pair[0].Rect.Height / 2));
                await Task.Delay(700);
                engine.Screenshot(Path.Combine(dir, "13a-drag-window-between.png"));
                await Glide(new Point(pair[0].Rect.Left + pair[0].Rect.Width / 2, pair[0].Rect.Bottom + 200));
                await Task.Delay(500);
            }
            (tiles2, _) = await engine.OverviewLayout();
            var plus = tiles2.Where(t => t.Kind == TileKind.NewDesk && t.Lane == 0).MaxBy(t => t.Rect.X).Rect;
            await Glide(new Point(plus.Left + plus.Width / 2, plus.Top + plus.Height / 2));
            await Task.Delay(300);
            engine.Screenshot(Path.Combine(dir, "13-drag-window.png"));
            Release();
            await Task.Delay(900);
            var landed = Desktops.WindowDesktop(researchHandle);
            Log.Write($"the Research window is now on a desktop in lane {(await engine.Ask(() => engine.LaneOf(landed)))}; lanes now: {await LanesNow(engine)}");
            engine.Screenshot(Path.Combine(dir, "14-after-drag-window.png"));

            // A middle click closes the Research desktop, which the window just left.
            int before = Desktops.Count;
            (tiles2, _) = await engine.OverviewLayout();
            var r2 = tiles2.First(t => t.Desktop == research).Rect;
            MiddleClick(r2.Left + r2.Width / 2, r2.Top + r2.Height / 2);
            await Task.Delay(900);
            Log.Write($"middle click on a desktop: {before} desktops before, {Desktops.Count} after");
            engine.Screenshot(Path.Combine(dir, "15-after-middle-click.png"));
            await Swipe(engine, 3, 0, 1, 0.28 * 0.8);
            await Task.Delay(1500);
            engine.Screenshot(Path.Combine(dir, "5-after.png"));
            await Task.Delay(1000);

            // The overlay, cloaked between swipes, must let clicks through to the windows below.
            var editorWindow = Application.OpenForms.Cast<Form>().First(f => f.Text == "Editor");
            bool clicked = false;
            editorWindow.MouseClick += (_, _) => clicked = true;
            var c = editorWindow.RectangleToScreen(editorWindow.ClientRectangle);
            Click(c.Left + c.Width / 2, c.Top + c.Height / 2);
            await Task.Delay(500);
            Log.Write(clicked ? "click reached the window under the overlay" : "CLICK BLOCKED by the overlay");
            await KeySwitches(engine, dir);
            await DragAcross(engine, dir);
            await WindowButtons(engine, dir, editor);
            await AppWindowsShown(engine, dir, top);
            await FullScreenTaskbar(engine, dir);
            await AltTab(engine, dir);
            // With Windows' setting that Lanes turns on, the taskbar keeps the apps of other desktops.
            {
                // A File Explorer window (another program than these test windows) moved to the
                // desktop below: its taskbar button shows only with the setting on.
                System.Diagnostics.Process.Start("explorer.exe", @"/n,C:\Windows");
                IntPtr fx = IntPtr.Zero;
                for (int i = 0; i < 60 && fx == IntPtr.Zero; i++) { await Task.Delay(100); fx = FindWindow("CabinetWClass", null); }
                Desktops.MoveWindow(fx, agent);
                await Task.Delay(1000);
                Log.Write($"File Explorer window {(fx == IntPtr.Zero ? "not found" : Desktops.WindowDesktop(fx) == agent ? "on the desktop below" : "still here")}");
                // First the taskbar as Windows ships it on a PC: this desktop's windows only.
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                    k.SetValue("VirtualDesktopTaskbarFilter", 1, Microsoft.Win32.RegistryValueKind.DWord);
                long t0 = Environment.TickCount64;
                await Bounded("telling the taskbar", () => SendMessageTimeout((IntPtr)0xFFFF, 0x001A, IntPtr.Zero, "TraySettings", 2, 3000, out _));
                Log.Write($"demo: taskbar told of this desktop's windows only in {Environment.TickCount64 - t0} ms");
                await Task.Delay(2000);
                using var shotBefore = TaskbarShot(Path.Combine(dir, "16-taskbar-this-desktop.png"));
                t0 = Environment.TickCount64;
                await Bounded("turning the setting on", TaskbarSetting.ShowAllDesktops);
                Log.Write($"demo: taskbar told of all desktops' windows in {Environment.TickCount64 - t0} ms");
                await Task.Delay(2000);
                using var shotAfter = TaskbarShot(Path.Combine(dir, "17-taskbar-all-desktops.png"));
                int changed = 0;
                for (int y = 0; y < shotBefore.Height; y++)
                    for (int x = shotBefore.Width / 4; x < shotBefore.Width * 3 / 4; x++)
                        if (shotBefore.GetPixel(x, y) != shotAfter.GetPixel(x, y)) changed++;
                Log.Write($"taskbar: {changed} pixels in the middle changed when windows of all desktops were turned on");
                await Bounded("giving the setting back", TaskbarSetting.Restore);
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced"))
                    k.DeleteValue("VirtualDesktopTaskbarFilter", false);
                if (fx != IntPtr.Zero) PostMessage(fx, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            }
            Tray.Instance?.ShowMenu(new Point(1800, 1000));
            await Task.Delay(800);
            engine.Screenshot(Path.Combine(dir, "6-tray-menu.png"));
            await Task.Delay(500);
            Log.Write("demo done");
        }
        catch (Exception e) { Log.Write($"demo: {e}"); }
        finally
        {
            await Task.Delay(500);
            Application.Exit();
        }
    }

    // Telling every window of a setting can stall on the runner: the demo goes on after a while.
    static async Task Bounded(string what, Action a)
    {
        var t = Task.Run(a);
        if (await Task.WhenAny(t, Task.Delay(10000)) != t) Log.Write($"demo: {what} has not returned in 10 s; going on");
    }

    static double _x0 = 0.3, _y0 = 0.3;

    // Fingers land, travel `distance` pad widths in the direction (dx, dy) at about 0.6 pad widths/s,
    // optionally stop and hold, then lift (unless `release` is false, to carry on in the next call).
    static async Task Swipe(Engine engine, int fingers, int dx, int dy, double distance, Func<Task>? hold = null, bool release = true, double continueFrom = 0, double speed = 0.6, string? earlyShot = null)
    {
        const int stepMs = 8;
        int steps = (int)Math.Ceiling((distance - continueFrom) / (speed * stepMs / 1000.0));
        double Pos(int i) => continueFrom + (distance - continueFrom) * i / Math.Max(1, steps);
        Finger[] At(double t) => Enumerable.Range(0, fingers).Select(f => new Finger((uint)(f + 1), _x0 + 0.08 * f + dx * t, _y0 + 0.02 * (f % 2) + dy * t)).ToArray();
        for (int i = 0; i <= steps; i++)
        {
            engine.Feed(new TouchFrame(0, At(Pos(i))));
            // About 60 ms after the swipe is recognised: the first frames must already be ours.
            if (earlyShot != null && i == 12) engine.Screenshot(earlyShot);
            await Task.Delay(stepMs);
        }
        if (hold != null)
        {
            // A touchpad keeps reporting while fingers rest on it.
            var still = At(distance);
            using var cts = new CancellationTokenSource();
            var keep = Task.Run(async () => { while (!cts.IsCancellationRequested) { engine.Feed(new TouchFrame(0, still)); await Task.Delay(stepMs); } });
            await Task.Delay(300);
            await hold();
            cts.Cancel();
            await keep;
        }
        if (release) engine.Feed(new TouchFrame(0, Array.Empty<Finger>()));
    }

    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string? cls, string? title);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr hwnd, int msg, IntPtr wParam, string lParam, int flags, int timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, uint data, IntPtr extra);

    static void Click(int x, int y)
    {
        SetCursorPos(x, y);
        mouse_event(0x2, 0, 0, 0, IntPtr.Zero);
        mouse_event(0x4, 0, 0, 0, IntPtr.Zero);
    }

    // The top-level windows shown now.
    static List<IntPtr> TopWindows()
    {
        var list = new List<IntPtr>();
        Native.EnumWindows((h, _) => { if (Native.IsWindowVisible(h)) list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    static string Describe(IntPtr h)
    {
        var f = Native.Frame(h);
        return $"{Native.ClassName(h)} \"{Native.WindowText(h)}\" {f.Left},{f.Top} {f.Width}x{f.Height}";
    }

    // The buttons over a window in the overview: Notes to full screen and back, then minimized
    // into its taskbar button (a picture as it goes).
    static async Task WindowButtons(Engine engine, string dir, Guid editor)
    {
        Desktops.Switch(editor);
        await Task.Delay(2500);
        engine.Snapshot();
        await Task.Delay(400);
        var notes = Application.OpenForms.Cast<Form>().First(f => f.Text == "Notes");
        var was = notes.Bounds;
        int desktops = Desktops.Count;
        await Swipe(engine, 3, 0, -1, 0.28 * 0.7);
        await Task.Delay(1500);
        async Task<List<Rectangle>> Hover()
        {
            var (_, windows) = await engine.OverviewLayout();
            var box = windows.First(w => w.Title == "Notes").Rect;
            _pointer = new Point(box.Left + box.Width / 2, box.Bottom + 40);
            SetCursorPos(_pointer.X, _pointer.Y);
            await Glide(new Point(box.Left + box.Width / 2, box.Top + box.Height / 2));
            await Task.Delay(400);
            return await engine.HoverButtons();
        }
        async Task Press(List<Rectangle> buttons, int k, int wait = 1500)
        {
            var b = buttons[k];
            await Glide(new Point(b.Left + b.Width / 2, b.Top + b.Height / 2));
            await Task.Delay(300);
            Click(b.Left + b.Width / 2, b.Top + b.Height / 2);
            await Task.Delay(wait);
        }
        var buttons = await Hover();
        if (buttons.Count != 3) { Log.Write("window buttons: none over Notes"); return; }
        engine.Screenshot(Path.Combine(dir, "4d-window-buttons.png"));
        await Press(buttons, 1);
        var screen = Screen.FromHandle(notes.Handle).Bounds;
        Log.Write($"window buttons: after full screen, Notes is at {notes.Bounds} ({(notes.Bounds == screen ? "the whole screen" : "NOT THE WHOLE SCREEN")}), {(AppWindows.InFullScreen(notes.Handle) ? "in" : "NOT IN")} full screen; "
            + $"{(Desktops.Count == desktops + 1 && Desktops.Current != editor && Desktops.WindowDesktop(notes.Handle) == Desktops.Current ? "on a desktop of its own, shown now" : "NOT ON A DESKTOP OF ITS OWN")}; the overview is {((await engine.OverviewLayout()).Windows.Count == 0 ? "closed" : "STILL OPEN")}; lanes {await LanesNow(engine)}");
        engine.Screenshot(Path.Combine(dir, "4e-full-screen.png"));
        await Swipe(engine, 3, 0, -1, 0.28 * 0.7);
        await Task.Delay(1500);
        buttons = await Hover();
        engine.Screenshot(Path.Combine(dir, "4g-full-screen-overview.png"));
        if (buttons.Count == 3) await Press(buttons, 1, 2500);
        Log.Write($"window buttons: back from full screen, Notes is at {notes.Bounds} ({(notes.Bounds == was ? "where it was" : $"NOT WHERE IT WAS, {was}")}); "
            + $"{(Desktops.Count == desktops && Desktops.Current == editor && Desktops.WindowDesktop(notes.Handle) == editor ? "on its old desktop, shown now, and the one made for it is gone" : "NOT BACK ON ITS OLD DESKTOP")}");
        engine.Screenshot(Path.Combine(dir, "4h-back-from-full-screen.png"));
        buttons = await Hover();
        if (buttons.Count == 3)
        {
            await Press(buttons, 0, 120);
            engine.Screenshot(Path.Combine(dir, "4f-minimizing.png"));
            await Task.Delay(1400);
        }
        Log.Write($"window buttons: after minimize, Notes is {(Native.IsIconic(notes.Handle) ? "minimized" : "NOT MINIMIZED")}; the overview shows {(await engine.OverviewLayout()).Windows.Count} windows");
        await Swipe(engine, 3, 0, 1, 0.28 * 0.8);
        await Task.Delay(1500);
        notes.WindowState = FormWindowState.Normal;
        await Task.Delay(500);
        Log.Write("window buttons: done");
    }

    // Outside the overview: Terminal minimized flies into the taskbar; a click on the test
    // windows' taskbar button (one app, several windows) spreads them all out, minimized
    // Terminal too, which picked comes back; minimized again and brought from another desktop,
    // it comes back there.
    static async Task AppWindowsShown(Engine engine, string dir, Guid other)
    {
        var terminal = Application.OpenForms.Cast<Form>().First(f => f.Text == "Terminal").Handle;
        var here = Desktops.Current;
        AppWindows.Activate(terminal);
        await Task.Delay(800);
        PostMessage(terminal, Native.WM_SYSCOMMAND, (IntPtr)Native.SC_MINIMIZE, IntPtr.Zero);
        await Task.Delay(130);
        engine.Screenshot(Path.Combine(dir, "20-minimizing.png"));
        await Task.Delay(1200);
        Log.Write($"app windows: Terminal {(Native.IsIconic(terminal) ? "minimized" : "NOT MINIMIZED")}");

        // The pointer over the taskbar has its buttons read; then a click on the test windows' one.
        var bar = Screen.PrimaryScreen!.Bounds with { Y = Screen.PrimaryScreen.WorkingArea.Bottom, Height = Screen.PrimaryScreen.Bounds.Bottom - Screen.PrimaryScreen.WorkingArea.Bottom };
        MoveTo(bar.Left + bar.Width / 2, bar.Top + bar.Height / 2);
        await Task.Delay(2500);
        var button = engine.Buttons?.Of(terminal);
        Log.Write($"app windows: the test windows' taskbar button {(button == null ? "NOT FOUND" : $"at {button.Rect}, {button.Windows.Length} windows")}");
        if (button != null)
        {
            // Resting there long enough for Windows' own row of thumbnails to come up first.
            MoveTo((button.Rect.Left + button.Rect.Right) / 2, (button.Rect.Top + button.Rect.Bottom) / 2);
            await Task.Delay(1200);
            Log.Write($"app windows: before the click Windows' thumbnails {(ThumbnailRows().Count == 0 ? "not shown" : "shown")}; on top: {OnTop()}");
            engine.Screenshot(Path.Combine(dir, "21a-before-click.png"));
            await Task.Delay(300);
            mouse_event(0x2, 0, 0, 0, IntPtr.Zero);
            mouse_event(0x4, 0, 0, 0, IntPtr.Zero);
            // A hand on a mouse is never quite still: the pointer moves a little, now over Lanes.
            await Task.Delay(300);
            MoveTo((button.Rect.Left + button.Rect.Right) / 2 + 4, (button.Rect.Top + button.Rect.Bottom) / 2);
        }
        else engine.AppClicked(new AppRef(AppIds.Of(terminal) ?? "", AppWindows.AppName(terminal)));
        await Task.Delay(1500);
        engine.Screenshot(Path.Combine(dir, "21-app-windows.png"));
        // The pointer has rested on the button all along: Windows' own row of thumbnails must not
        // have come up over the app's windows.
        var rows = ThumbnailRows();
        Log.Write($"app windows: Windows' thumbnails {(rows.Count == 0 ? "not shown" : $"SHOWN ({string.Join(", ", rows.Select(Describe))})")}; on top: {OnTop()}");
        if (button != null)
        {
            // A click on the same button, now under Lanes' picture of the taskbar, puts them away;
            // one more brings them back.
            var at = new Point((button.Rect.Left + button.Rect.Right) / 2, (button.Rect.Top + button.Rect.Bottom) / 2);
            Click(at.X, at.Y);
            await Task.Delay(1200);
            bool closed = (await engine.OverviewLayout()).Windows.Count == 0;
            Click(at.X, at.Y);
            await Task.Delay(1500);
            Log.Write($"app windows: the button clicked again {(closed ? "put them away" : "DID NOT PUT THEM AWAY")}, and once more {((await engine.OverviewLayout()).Windows.Count > 0 ? "brought them back" : "DID NOT BRING THEM BACK")}");
        }
        var (_, shown) = await engine.OverviewLayout();
        Log.Write($"app windows: {shown.Count} shown: {string.Join(", ", shown.Select(w => w.Title))}");
        if (shown.FirstOrDefault(w => w.Title == "Terminal") is { Title: not null } t)
        {
            Click(t.Rect.Left + t.Rect.Width / 2, t.Rect.Top + t.Rect.Height / 2);
            await Task.Delay(150);
            engine.Screenshot(Path.Combine(dir, "22-app-window-picked.png"));
            await Task.Delay(1500);
        }
        Log.Write($"app windows: Terminal picked is {(Native.IsIconic(terminal) ? "STILL MINIMIZED" : "back")}, {(GetForegroundWindow() == terminal ? "in front" : "NOT IN FRONT")}; the overview is {((await engine.OverviewLayout()).Windows.Count == 0 ? "closed" : "STILL OPEN")}");

        // Minimized here, brought from another desktop: it comes to that one.
        PostMessage(terminal, Native.WM_SYSCOMMAND, (IntPtr)Native.SC_MINIMIZE, IntPtr.Zero);
        await Task.Delay(1000);
        Desktops.Switch(other);
        await Task.Delay(2500);
        engine.Snapshot();
        await Task.Delay(400);
        engine.Bring(terminal);
        await Task.Delay(170);
        engine.Screenshot(Path.Combine(dir, "23-coming-back.png"));
        await Task.Delay(1200);
        Log.Write($"app windows: Terminal brought from another desktop is {(Native.IsIconic(terminal) ? "STILL MINIMIZED" : "back")}, {(Desktops.WindowDesktop(terminal) == Desktops.Current ? "on this desktop" : "NOT ON THIS DESKTOP")}, {(GetForegroundWindow() == terminal ? "in front" : "NOT IN FRONT")}");
        Desktops.MoveWindow(terminal, here);
        Desktops.Switch(here);
        await Task.Delay(2500);
    }

    // The windows shown, front to back, down to Lanes' overlay.
    static string OnTop() => string.Join("; ", TopWindows().TakeWhile(h => Native.WindowText(h) != "Lanes")
        .Where(h => !Native.Cloaked(h)).Take(12).Select(Describe));

    // Windows' pop-ups over the taskbar, its row of thumbnails among them.
    static List<IntPtr> ThumbnailRows() =>
        TopWindows().Where(h => Native.ClassName(h) == "Xaml_WindowedPopupClass" && !Native.Cloaked(h) && Native.Frame(h).Width > 1).ToList();

    // Win+Ctrl+arrows: up to the lane above (a picture as it goes) and back down, then along
    // the lane and back; each lands where a swipe that way would.
    static async Task KeySwitches(Engine engine, string dir)
    {
        async Task<string> Press(Direction way, ushort vk, string? shot = null)
        {
            var expected = await engine.Ask(() => engine.Beside(way)) ?? Desktops.Current;
            Key(0x5B, false); Key(0xA2, false); Key(vk, false); Key(vk, true); Key(0xA2, true); Key(0x5B, true);
            if (shot != null)
            {
                await Task.Delay(140);
                engine.Screenshot(Path.Combine(dir, shot));
            }
            await Task.Delay(1500);
            return $"{way} {(Desktops.Current == expected ? "landed where a swipe would" : "LANDED ELSEWHERE")}";
        }
        var start = Desktops.Current;
        var done = new List<string>
        {
            await Press(Direction.Up, 0x26, "24-key-up.png"),
            await Press(Direction.Down, 0x28),
            await Press(Direction.Right, 0x27),
            await Press(Direction.Left, 0x25),
        };
        Log.Write($"keys: {string.Join(", ", done)}; {(Desktops.Current == start ? "back where they started" : "NOT BACK")}; in front {Describe(GetForegroundWindow())}");
    }

    // Something held with the button down and a finger still on the touchpad, as a file dragged
    // with it, taken to the lane above by Win+Ctrl+Up and dropped on a window there.
    static async Task DragAcross(Engine engine, string dir)
    {
        if (await engine.Ask(() => engine.Beside(Direction.Up)) is not Guid above) { Log.Write("drag by keys: NO DESKTOP ABOVE"); return; }
        var here = Desktops.Current;
        var area = Screen.PrimaryScreen!.WorkingArea;
        var box = new Rectangle(area.Left + area.Width / 3, area.Top + area.Height / 3, area.Width / 3, area.Height / 3);
        Form Window(string title, Color back) => new() { Text = title, BackColor = back, StartPosition = FormStartPosition.Manual, Bounds = box, ShowInTaskbar = true };

        string got = "NOTHING";
        using var target = Window("Drop here", Color.FromArgb(0x20, 0x50, 0x30));
        target.AllowDrop = true;
        target.DragEnter += (_, e) => e.Effect = DragDropEffects.Copy;
        target.DragDrop += (_, e) => got = e.Data?.GetData(DataFormats.Text) as string ?? "SOMETHING ELSE";
        target.Show();
        Desktops.MoveWindow(target.Handle, above);

        // On a thread of its own, as another program's would be: dragging holds its thread up.
        var shown = new TaskCompletionSource<Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool dragging = false;
        var thread = new Thread(() =>
        {
            var source = Window("Drag from here", Color.FromArgb(0x50, 0x30, 0x20));
            source.MouseDown += (_, _) =>
            {
                Volatile.Write(ref dragging, true);
                source.DoDragDrop("the file", DragDropEffects.All);
                Volatile.Write(ref dragging, false);
            };
            source.Shown += (_, _) => shown.SetResult(source);
            Application.Run(source);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var from = await shown.Task;
        AppWindows.Activate(from.Handle);
        await Task.Delay(800);

        using var cts = new CancellationTokenSource();
        var finger = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested) { engine.Feed(new TouchFrame(0, new[] { new Finger(1, 0.5, 0.3) })); await Task.Delay(8); }
        });
        int x = box.Left + box.Width / 2, y = box.Top + box.Height / 2;
        MoveTo(x, y);
        await Task.Delay(100);
        mouse_event(0x2, 0, 0, 0, IntPtr.Zero);
        for (int i = 1; i <= 10; i++) { await Task.Delay(30); MoveTo(x + 4 * i, y); }
        bool began = Volatile.Read(ref dragging);
        Key(0x5B, false); Key(0xA2, false);
        await Task.Delay(100);
        Key(0x26, false); Key(0x26, true);
        await Task.Delay(140);
        engine.Screenshot(Path.Combine(dir, "25-key-drag.png"));
        Key(0xA2, true); Key(0x5B, true);
        await Task.Delay(1500);
        bool there = Desktops.Current == above, held = Volatile.Read(ref dragging);
        for (int i = 9; i >= 0; i--) { MoveTo(x + 4 * i, y); await Task.Delay(30); }
        engine.Screenshot(Path.Combine(dir, "26-key-drag-there.png"));
        await Task.Delay(300);
        Release();
        cts.Cancel();
        await finger;
        engine.Feed(new TouchFrame(0, Array.Empty<Finger>()));
        await Task.Delay(500);
        Log.Write($"drag by keys: {(began ? "began" : "DID NOT BEGIN")}, {(there ? "went to the desktop above" : "STAYED ON ITS DESKTOP")}, {(held ? "still held there" : "LET GO ON THE WAY")}, the window there got {got}");
        from.BeginInvoke(from.Close);
        target.Close();
        Desktops.Switch(here);
        await Task.Delay(2500);
    }

    // Moves the pointer as a mouse would (low-level hooks see it).
    static void MoveTo(int x, int y)
    {
        var b = SystemInformation.VirtualScreen;
        mouse_event(0x8001 | 0x4000 /* MOVE | ABSOLUTE | VIRTUALDESK */, (x - b.Left) * 65535 / (b.Width - 1), (y - b.Top) * 65535 / (b.Height - 1), 0, IntPtr.Zero);
        _pointer = new Point(x, y);
    }

    // A browser in full screen, as with a video, lies over the taskbar; in the overview the real
    // taskbar is in front of it (what is under the pointer there is the taskbar), and after the
    // overview the browser is in front again. Chrome tells the taskbar itself that it is in full
    // screen, which a plain window does not.
    static async Task FullScreenTaskbar(Engine engine, string dir)
    {
        var screen = Screen.PrimaryScreen!;
        string? chrome = new[] { @"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe" }.FirstOrDefault(File.Exists);
        System.Diagnostics.Process? browser = null;
        Form? form = null;
        IntPtr full = IntPtr.Zero;
        if (chrome != null)
        {
            string profile = Path.Combine(Path.GetTempPath(), "lanes-demo-chrome");
            browser = System.Diagnostics.Process.Start(chrome, $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check --start-fullscreen \"data:text/html,<title>Video</title><body style='background:%23302040'>\"");
            for (int i = 0; i < 100 && full == IntPtr.Zero; i++)
            {
                await Task.Delay(100);
                full = TopWindows().FirstOrDefault(h => Native.ClassName(h) == "Chrome_WidgetWin_1" && Native.WindowText(h).StartsWith("Video"));
            }
            Log.Write($"full screen: Chrome's window {(full == IntPtr.Zero ? "not found" : Describe(full))}");
        }
        if (full == IntPtr.Zero)
        {
            form = new Form { Text = "Video", BackColor = Color.FromArgb(0x20, 0x10, 0x30), FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = screen.Bounds, ShowInTaskbar = true };
            form.Show();
            full = form.Handle;
        }
        await Task.Delay(1000);
        AppWindows.Activate(full);
        await Task.Delay(1500);
        engine.Snapshot();
        await Task.Delay(500);
        var b = screen.Bounds; var w = screen.WorkingArea;
        var bar = w.Bottom < b.Bottom ? Rectangle.FromLTRB(b.Left, w.Bottom, b.Right, b.Bottom) : Rectangle.FromLTRB(b.Left, b.Top, b.Right, w.Top);
        if (bar.Height == 0) bar = Rectangle.FromLTRB(b.Left, b.Bottom - 48, b.Right, b.Bottom);
        var at = new Native.POINT { X = bar.Left + 8, Y = (bar.Top + bar.Bottom) / 2 };
        string Under() => Native.GetAncestor(WindowFromPoint(at), 2) is var h ? $"{Native.ClassName(h)} \"{Native.WindowText(h)}\"" : "";
        string Front() => Native.ClassName(GetForegroundWindow());
        Log.Write($"full screen: under the taskbar's place before the overview: {Under()}; in front: {Front()}");
        await Swipe(engine, 3, 0, -1, 0.28 * 0.7);
        await Task.Delay(1500);
        Log.Write($"full screen: in the overview: {Under()}; in front: {Front()}");
        engine.Screenshot(Path.Combine(dir, "19-full-screen-overview.png"));
        await Swipe(engine, 3, 0, 1, 0.28 * 0.8);
        await Task.Delay(1500);
        Log.Write($"full screen: after the overview closed: {Under()}; in front: {Front()}");
        if (browser != null)
        {
            // Lanes' full screen on a browser is the browser's own (F11): out of the one Chrome
            // started in, a window with a frame; in by Lanes, the whole screen again; out by Lanes.
            SendKeys.SendWait("{F11}");
            await Task.Delay(1500);
            string windowed = Describe(full);
            AppWindows.FullScreen(full);
            await Task.Delay(1000);
            string inFull = Describe(full);
            AppWindows.LeaveFullScreen(full);
            await Task.Delay(1000);
            Log.Write($"full screen: Chrome in a window {windowed}; by Lanes {inFull}; back {Describe(full)}");
            // Win+Tab opens the overview and closes it.
            async Task WinTab()
            {
                keybd_event(0x5B, 0, 0, IntPtr.Zero); keybd_event(0x09, 0, 0, IntPtr.Zero);
                keybd_event(0x09, 0, 2, IntPtr.Zero); keybd_event(0x5B, 0, 2, IntPtr.Zero);
                await Task.Delay(1500);
            }
            await WinTab();
            int open = (await engine.OverviewLayout()).Windows.Count;
            engine.Screenshot(Path.Combine(dir, "20-win-tab.png"));
            await WinTab();
            Log.Write($"win+tab: the overview {(open > 0 ? "opened" : "DID NOT OPEN")}, then {((await engine.OverviewLayout()).Windows.Count == 0 ? "closed" : "STAYED OPEN")}; in front {Describe(GetForegroundWindow())}");
            await CheckNewTab(full);
        }
        form?.Close();
        try { browser?.Kill(entireProcessTree: true); } catch { }
        await Task.Delay(800);
    }

    // On the isolated demo machine only. Opening the New Tab side panel can
    // activate the whole browser even through MSAA. Observe the whole interval,
    // including any brief activation that ends before the call returns.
    delegate void ForegroundEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, ForegroundEvent handler,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);

    static async Task CheckNewTab(IntPtr browser)
    {
        AppWindows.Activate(browser);
        await Task.Delay(300);
        if (GetForegroundWindow() != browser) throw new Exception("demo Chrome is not ready");
        SendKeys.SendWait("^t");
        await Task.Delay(1100);
        // Keep the new tab where Chrome created it. As in the real case the
        // user is on another desktop before the background call starts.
        var there = Desktops.Current;
        var here = Desktops.All().First(d => d != there);
        Desktops.Switch(here);
        await Task.Delay(1600);
        // The shell can retain the old foreground HWND on an empty desktop.
        // Give the user a distinct, verifiably focused app for the experiment.
        using var editor = new Form { Text = "Foreground test", Width = 480, Height = 300 };
        editor.Show();
        AppWindows.Activate(editor.Handle);
        await Task.Delay(400);
        Native.GetWindowThreadProcessId(browser, out uint pid);
        var previous = GetForegroundWindow();
        Log.Write($"New Tab setup: {Describe(browser)}, pid {pid}, shell reports current={Desktops.OnCurrent(browser)}, " +
            $"cloaked={Native.CloakedByShell(browser)}, focused editor={previous == editor.Handle}");
        if (pid == 0 || Desktops.Current != here || Desktops.WindowDesktop(browser) != there ||
            previous != editor.Handle || !Native.CloakedByShell(browser) || Desktops.WindowDesktop(editor.Handle) != here)
            throw new Exception("demo Chrome and the foreground editor must be on different desktops");
        bool activated = false;
        ForegroundEvent record = (_, _, _, _, _, _, _) => activated = true;
        var hook = SetWinEventHook(3, 3, IntPtr.Zero, record, pid, 0, 0);
        if (hook == IntPtr.Zero) throw new Exception("foreground event hook unavailable");
        try
        {
            var result = AgentServer.Call("lanes_invoke", new System.Text.Json.Nodes.JsonObject
            {
                ["desktop_id"] = there.ToString(), ["pid"] = pid, ["window_id"] = browser.ToInt64(),
                ["document"] = "chrome://new-tab-page/", ["label"] = "Customize this page"
            });
            await Task.Delay(600);
            if ((bool?)result["isError"] != true || (bool?)result["structuredContent"]?["sent"] != false ||
                activated || GetForegroundWindow() != previous || Desktops.Current != here)
                throw new Exception("internal Chrome action was not safely refused");
            Log.Write("Chrome New Tab refused before dispatch, no foreground event");
        }
        finally { UnhookWinEvent(hook); GC.KeepAlive(record); }
        editor.Close();
        Desktops.Switch(there);
        await Task.Delay(600);
    }

    // Alt+Tab with Alt held through two Tabs: the switcher's panel, then the app picked in front.
    // File Explorer and Notepad, two programs other than these test windows, are the last used,
    // so the second Tab picks the test windows' app.
    static async Task AltTab(Engine engine, string dir)
    {
        System.Diagnostics.Process.Start("explorer.exe", @"/n,C:\Windows");
        IntPtr fx = IntPtr.Zero, pad = IntPtr.Zero;
        for (int i = 0; i < 60 && fx == IntPtr.Zero; i++) { await Task.Delay(100); fx = FindWindow("CabinetWClass", null); }
        await Task.Delay(800);
        try { System.Diagnostics.Process.Start("notepad.exe"); } catch (Exception e) { Log.Write($"alt+tab: no Notepad: {e.Message}"); }
        for (int i = 0; i < 60 && pad == IntPtr.Zero; i++) { await Task.Delay(100); pad = FindWindow("Notepad", null); }
        await Task.Delay(1000);
        Log.Write($"alt+tab: in front before: {Describe(GetForegroundWindow())}");
        // The panel is left out of screen pictures; here it is wanted in them.
        Native.SetWindowDisplayAffinity(FindWindow(null, "Lanes switcher"), Native.WDA_NONE);
        Key(0xA4, false);
        Key(0x09, false); Key(0x09, true);
        await Task.Delay(150);
        Key(0x09, false); Key(0x09, true);
        await Task.Delay(400);
        engine.Screenshot(Path.Combine(dir, "alt-tab.png"));
        await Task.Delay(400);
        Key(0xA4, true);
        await Task.Delay(1000);
        Log.Write($"alt+tab: in front after: {Describe(GetForegroundWindow())}");
        foreach (var w in new[] { pad, fx })
            if (w != IntPtr.Zero) PostMessage(w, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
        await Task.Delay(800);
    }

    static void Key(ushort vk, bool up)
    {
        var input = new Native.INPUT { Type = Native.INPUT_KEYBOARD, U = new Native.InputUnion { Keyboard = new Native.KEYBDINPUT { Vk = vk, Flags = up ? Native.KEYEVENTF_KEYUP : 0 } } };
        Native.SendInput(1, new[] { input }, Marshal.SizeOf<Native.INPUT>());
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.POINT pt);

    static async Task<string> LanesNow(Engine engine) =>
        await engine.Ask(() => engine.LanesText());

    // Presses on a box and pulls far enough for a drag to start.
    static async Task PressAndPull(Rectangle box, int pull)
    {
        var at = new Point(box.Left + box.Width / 2, box.Top + box.Height / 2);
        SetCursorPos(at.X, at.Y);
        await Task.Delay(100);
        mouse_event(0x2, 0, 0, 0, IntPtr.Zero);
        await Task.Delay(100);
        for (int i = 1; i <= 6; i++) { SetCursorPos(at.X, at.Y - pull * i / 6); await Task.Delay(16); }
        _pointer = new Point(at.X, at.Y - pull);
        await Task.Delay(300);
    }

    static Point _pointer;

    static async Task Glide(Point to)
    {
        var from = _pointer;
        for (int i = 1; i <= 30; i++)
        {
            SetCursorPos(from.X + (to.X - from.X) * i / 30, from.Y + (to.Y - from.Y) * i / 30);
            await Task.Delay(16);
        }
        _pointer = to;
    }

    static void Release() => mouse_event(0x4, 0, 0, 0, IntPtr.Zero);

    static void MiddleClick(int x, int y)
    {
        SetCursorPos(x, y);
        mouse_event(0x20, 0, 0, 0, IntPtr.Zero);
        mouse_event(0x40, 0, 0, 0, IntPtr.Zero);
    }

    // Finds Windows' "Desktop N" pill (or Lanes' copy) in a screenshot and logs where it is and
    // where its text is, for both, side by side.
    static void ComparePills(string dir)
    {
        foreach (var name in new[] { "pill-windows", "pill-lanes" })
        {
            string path = Path.Combine(dir, name + ".png");
            if (!File.Exists(path)) { Log.Write($"{name}: no screenshot"); continue; }
            using var b = new Bitmap(path);
            int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
            int bottom = Screen.PrimaryScreen!.WorkingArea.Bottom;
            for (int y = bottom - 120; y < bottom; y++)
                for (int x = b.Width / 2 - 300; x < b.Width / 2 + 300; x++)
                {
                    var c = b.GetPixel(x, y);
                    if (Math.Abs(c.R - 44) <= 2 && Math.Abs(c.G - 44) <= 2 && Math.Abs(c.B - 44) <= 2)
                    { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
                }
            if (maxX < 0) { Log.Write($"{name}: no pill found"); continue; }
            int tx0 = int.MaxValue, ty0 = int.MaxValue, tx1 = -1, ty1 = -1;
            for (int y = minY + 2; y < maxY - 1; y++)
                for (int x = minX + 2; x < maxX - 1; x++)
                    if (b.GetPixel(x, y).R > 90) { tx0 = Math.Min(tx0, x); tx1 = Math.Max(tx1, x); ty0 = Math.Min(ty0, y); ty1 = Math.Max(ty1, y); }
            Log.Write($"{name}: pill {minX},{minY} {maxX - minX + 1}x{maxY - minY + 1}; text {tx0},{ty0} {tx1 - tx0 + 1}x{ty1 - ty0 + 1}");
            var box = Rectangle.Intersect(new Rectangle(minX - 6, minY - 6, maxX - minX + 13, maxY - minY + 13), new Rectangle(0, 0, b.Width, b.Height));
            using var crop = b.Clone(box, b.PixelFormat);
            crop.Save(Path.Combine(dir, name + "-crop.png"));
        }
    }

    // Takes pictures of the screen while a swipe plays, for the animations in the README.
    sealed class Recorder
    {
        readonly List<(long Ms, Bitmap Frame)> _frames = new();
        Thread? _thread;
        volatile bool _on;

        public void Start()
        {
            _on = true;
            var screen = Native.PrimaryMonitor().Monitor;
            _thread = new Thread(() =>
            {
                long t0 = Environment.TickCount64;
                while (_on)
                {
                    long t = Environment.TickCount64;
                    using var p = Capture.Screen(screen);
                    var small = new Bitmap(960, 540);
                    using (var src = new Bitmap(p.Width, p.Height, p.Width * 4, System.Drawing.Imaging.PixelFormat.Format32bppRgb, p.Data))
                    using (var g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                        g.DrawImage(src, 0, 0, 960, 540);
                    }
                    lock (_frames) _frames.Add((t - t0, small));
                    int wait = (int)(40 - (Environment.TickCount64 - t));
                    if (wait > 0) Thread.Sleep(wait);
                }
            }) { IsBackground = true };
            _thread.Start();
        }

        public void Stop(string dir, string name)
        {
            _on = false;
            _thread?.Join();
            string folder = Path.Combine(dir, name);
            Directory.CreateDirectory(folder);
            var times = new List<string>();
            for (int i = 0; i < _frames.Count; i++)
            {
                _frames[i].Frame.Save(Path.Combine(folder, $"{i:D4}.png"));
                times.Add(_frames[i].Ms.ToString());
                _frames[i].Frame.Dispose();
            }
            File.WriteAllLines(Path.Combine(folder, "times.txt"), times);
            Log.Write($"recorded {name}: {_frames.Count} frames");
        }
    }

    static Bitmap TaskbarShot(string path)
    {
        var screen = Screen.PrimaryScreen!;
        var b = screen.Bounds; var w = screen.WorkingArea;
        var r = w.Bottom < b.Bottom ? Rectangle.FromLTRB(b.Left, w.Bottom, b.Right, b.Bottom) : Rectangle.FromLTRB(b.Left, b.Top, b.Right, w.Top);
        var bmp = new Bitmap(r.Width, Math.Max(1, r.Height));
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Location, Point.Empty, bmp.Size);
        bmp.Save(path);
        return bmp;
    }

    static void Open(string title, Color back, Color accent, Rectangle at, Guid desktop)
    {
        // Laid out for 1536x864 (1920x1080 at 125%); scaled to the real screen.
        var wa = Screen.PrimaryScreen!.WorkingArea;
        double k = Math.Min(wa.Width / 1536.0, (wa.Height + 48) / 864.0);
        at = new Rectangle((int)(at.X * k), (int)(at.Y * k), (int)(at.Width * k), (int)(at.Height * k));
        var f = new Form
        {
            Text = title,
            BackColor = back,
            StartPosition = FormStartPosition.Manual,
            Bounds = at,
            ShowInTaskbar = true,
        };
        f.Paint += (_, e) =>
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            bool light = back.GetBrightness() > 0.5f;
            using var line = new SolidBrush(light ? Color.FromArgb(40, 0, 0, 0) : Color.FromArgb(40, 255, 255, 255));
            using var acc = new SolidBrush(accent);
            using var font = new Font("Segoe UI", 28, FontStyle.Bold);
            g.FillRectangle(acc, 32, 32, 56, 56);
            g.DrawString(title, font, light ? Brushes.Black : Brushes.White, 104, 34);
            for (int i = 0; i < 14; i++) g.FillRectangle(line, 32, 120 + i * 28, 140 + (i * 97) % (Math.Max(200, f.ClientSize.Width - 200)), 10);
        };
        f.Show();
        Desktops.MoveWindow(f.Handle, desktop);
    }
}
