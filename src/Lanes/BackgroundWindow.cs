using System.Diagnostics;
using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// A short-lived, unelevated process owns the disable/enable pair. It survives its
// MCP client disappearing. Never takes a global foreground lock or switches the
// user back after a click. Only one off-desktop window and its controls are involved.
sealed class BackgroundWindow : IDisposable
{
    const string Marker = "Lanes.BackgroundWindow";
    // NOACTIVATE alone removes an ordinary window from the taskbar. Adding it
    // back then strands it on the current desktop (#5711 in Cua). Apply both
    // bits in *one* write so it keeps its taskbar button throughout the call.
    const long InputStyle = WS_EX_NOACTIVATE | WS_EX_APPWINDOW;
    // Cua's run_steps deadline is 60 seconds, waits included. The normal release
    // is EOF, a user arriving on this desktop, or a window ownership change.
    const int LimitMs = 65000, SettleMs = 240;
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr h, bool enable);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int which);
    [DllImport("kernel32.dll")] static extern bool PeekNamedPipe(IntPtr pipe, IntPtr buffer, uint size,
        IntPtr read, out uint available, IntPtr remaining);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    static IntPtr Popup(IntPtr h)
    {
        IntPtr p = GetWindow(h, 6 /* GW_ENABLEDPOPUP */);
        return p == h ? IntPtr.Zero : p;
    }
    static bool OwnedTool(IntPtr h, IntPtr popup) => GetWindow(popup, 4 /* GW_OWNER */) == h
        && (GetWindowLongPtr(popup, GWL_EXSTYLE).ToInt64() & WS_EX_TOOLWINDOW) != 0
        && ClassName(popup) != "#32770";
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetProp(IntPtr h, string key);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetProp(IntPtr h, string key, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr RemoveProp(IntPtr h, string key);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEvent handler,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    delegate void WinEvent(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);

    readonly Process _worker;
    readonly IntPtr _enabledOwner;
    bool _done;
    public string Status { get; private set; } = "unverified";

    BackgroundWindow(Process worker, IntPtr enabledOwner) => (_worker, _enabledOwner) = (worker, enabledOwner);

    // Explorer's view of a window and its desktop ID can disagree during a
    // switch. Never let a hidden frame reach the driver's same-desktop path.
    public static bool Local(IntPtr h)
    {
        var desk = Desktops.WindowDesktop(h);
        return desk != Guid.Empty && desk == Desktops.Current && Desktops.OnCurrent(h) && !Cloaked(h);
    }

    public static BackgroundWindow? Acquire(AgentTarget target, IntPtr child = default, Guid? expected = null,
        bool currentOnly = false)
    {
        var h = (IntPtr)target.Window;
        if (!IsWindow(h) || GetWindowThreadProcessId(h, out uint pid) == 0 || pid != target.Pid)
            throw new InvalidOperationException("Window closed or changed. Refresh lanes_layout.");
        var layout = AgentDesktops.Read();
        var desktop = Desktops.WindowDesktop(h);
        if (expected.HasValue && expected != desktop)
            throw new InvalidOperationException("Window moved. Refresh lanes_layout.");
        if (Desktops.OnCurrent(h))
        {
            if (expected.HasValue || child != IntPtr.Zero || !Local(h))
                throw new InvalidOperationException("Desktop changed. Refresh lanes_layout and get_window_state.");
            return null; // Leave same-desktop delivery to the driver.
        }
        if (currentOnly)
            throw new InvalidOperationException("Chromium left the current desktop. Refresh get_window_state.");
        if (layout.Find(desktop) is not { } d || d.Number == layout.CurrentDesktop)
            throw new InvalidOperationException("Unknown or changing window desktop.");
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--background-window", target.Pid.ToString(), target.Window.ToString(), desktop.ToString(), child.ToString() }
        };
        var guard = new BackgroundWindow(Process.Start(start) ?? throw new IOException("Cannot start Lanes helper."),
            child == IntPtr.Zero ? IntPtr.Zero : h);
        try
        {
            var ready = guard._worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (ready != "ready") throw new InvalidOperationException(ready ?? "Window guard failed.");
            return guard;
        }
        catch { guard.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (_done) return;
        _done = true;
        try
        {
            _worker.StandardInput.Close();
            if (_worker.WaitForExit(1250)) Status = _worker.StandardOutput.ReadLine() ?? "unverified";
        }
        catch (IOException) { }
        finally { _worker.Dispose(); }
    }

    public bool Holds(IntPtr hwnd) =>
        !_done && !_worker.HasExited && GetProp(hwnd, Marker) == (IntPtr)_worker.Id &&
        IsWindowEnabled(hwnd) == (hwnd == _enabledOwner);

    internal static bool IsHeld(IntPtr h) => GetProp(h, Marker) != IntPtr.Zero;

    // Installation stops processes named Lanes, which can include the stdio
    // server. Its helper must live through EOF to undo every temporary change.
    internal static Mutex ReserveProcess(int pid, out bool available) =>
        new(false, $@"Global\Lanes.WindowGuard.{pid}", out available);

    internal static T Exclusive<T>(IntPtr h, Func<T> action)
    {
        using var gate = new Mutex(false, $@"Local\Lanes.Input.{h}");
        try { if (!gate.WaitOne(0)) throw new InvalidOperationException("Another action is in progress in this window."); }
        catch (AbandonedMutexException) { }
        try { return action(); }
        finally { gate.ReleaseMutex(); }
    }

    public static int Guard(string pidArg, string hwndArg, string desktopArg, string childArg)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        try
        {
            using var reservation = ReserveProcess(Environment.ProcessId, out bool available);
            if (!available) throw new InvalidOperationException("Guard process is stopping.");
            uint pid = uint.Parse(pidArg);
            IntPtr h = (IntPtr)long.Parse(hwndArg);
            Guid source = Guid.Parse(desktopArg);
            return Exclusive(h, () => Run(h, pid, source, (IntPtr)long.Parse(childArg), output));
        }
        catch (Exception e)
        {
            try { output.WriteLine(e.Message.ReplaceLineEndings(" ")); } catch { }
            return 1;
        }
    }

    // On a form, address just the one native control by handle. A classic
    // BUTTON can still activate itself if only the parent is disabled.
    static List<IntPtr> Targets(IntPtr root, IntPtr child, uint pid)
    {
        var targets = new List<IntPtr> { root };
        var popup = Popup(root);
        if (popup != IntPtr.Zero)
        {
            // Browsers can keep a modeless tool window anchored to the frame.
            // Hold it too, without dismissing it or answering any permission prompt.
            if (!OwnedTool(root, popup) || GetWindowThreadProcessId(popup, out uint app) == 0
                || app != pid || GetForegroundWindow() == popup || IsHungAppWindow(popup))
                throw new InvalidOperationException("Window has an active dialog.");
            targets.Insert(0, popup); // restore after the main window
        }
        if (child != IntPtr.Zero)
        {
            if (!AgentControls.Eligible(root, child, pid))
                throw new InvalidOperationException("Native control is no longer available.");
            targets.Add(child);
            return targets;
        }
        foreach (var c in AgentControls.Children(root))
        {
            if (!IsWindowEnabled(c)) continue;
            if (ClassName(c) == "Chrome_RenderWidgetHostHWND" && GetWindowThreadProcessId(c, out uint owner) != 0 && owner == pid)
                targets.Add(c);
            else if (IsWindowVisible(c))
                throw new InvalidOperationException("Window has native child controls. Use lanes_controls and lanes_control.");
        }
        return targets;
    }

    static int Run(IntPtr h, uint pid, Guid source, IntPtr child, StreamWriter output)
    {
        AgentDesktops.Read();
        AgentDesktops.Verify(h, pid, source);
        if (Desktops.OnCurrent(h) || Desktops.Current == source || IsHungAppWindow(h) || !IsWindowEnabled(h))
            throw new InvalidOperationException("The target is in use, unresponsive or has a modal dialog.");
        var targets = Targets(h, child, pid);
        // A native button's handler may enter a modal loop and stay there
        // past the send timeout. Leave the owner enabled so the application
        // alone owns its disable/enable pair. NOACTIVATE still covers the frame.
        bool KeepEnabled(IntPtr w) => w == h && child != IntPtr.Zero;
        var marker = (IntPtr)Environment.ProcessId;
        bool raised = false, changed = false;
        WinEvent onFront = (_, _, window, _, _, _, _) =>
        {
            GetWindowThreadProcessId(window, out uint app);
            if (window == h || app == pid) raised = true;
        };
        var hook = SetWinEventHook(3, 3, IntPtr.Zero, onFront, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND, out of context
        if (hook == IntPtr.Zero) throw new InvalidOperationException("Cannot observe foreground changes.");
        var held = new List<IntPtr>();
        string status = "timeout";
        long addedStyle = 0;
        var clock = Stopwatch.StartNew();
        var input = GetStdHandle(-10);
        bool InFlight() => PeekNamedPipe(input, IntPtr.Zero, 0, IntPtr.Zero, out uint available, IntPtr.Zero) && available == 0;
        try
        {
            foreach (var w in targets)
            {
                if (Desktops.OnCurrent(h) || GetForegroundWindow() == h || GetForegroundWindow() == w || !IsWindowEnabled(w)
                    || GetWindowThreadProcessId(w, out uint app) == 0 || app != pid
                    || w != h && !IsChild(h, w) && !OwnedTool(h, w))
                    throw new InvalidOperationException("Window changed before input.");
                if (GetProp(w, Marker) != IntPtr.Zero || !SetProp(w, Marker, marker))
                    throw new InvalidOperationException("Window cannot be guarded at this integrity level.");
                if (!KeepEnabled(w) && EnableWindow(w, false)) // nonzero means it was already disabled
                {
                    RemoveProp(w, Marker);
                    throw new InvalidOperationException("Window was already disabled.");
                }
                held.Add(w);
            }
            long style = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
            addedStyle = InputStyle & ~style;
            SetWindowLongPtr(h, GWL_EXSTYLE, (IntPtr)(style | InputStyle));
            // A navigation can retire a renderer or reparent it to a hidden
            // holder. Keep protecting the frame until the call has settled.
            bool Lost() => (GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & InputStyle) != InputStyle ||
                held.Any(w => (w == h || w == child) && (!IsWindow(w) || GetProp(w, Marker) != marker ||
                    IsWindowEnabled(w) != KeepEnabled(w) || w != h && !IsChild(h, w)));
            if (Lost() || Popup(h) != IntPtr.Zero || Desktops.WindowDesktop(h) != source ||
                Desktops.OnCurrent(h) || !CloakedByShell(h))
                throw new InvalidOperationException("Window guard was not established.");
            // Poll the anonymous control pipe without a blocked reader thread. EOF on
            // the parent's exit works even when there was no chance to run Dispose.
            output.WriteLine("ready");
            long? finished = null;
            while (clock.ElapsedMilliseconds < LimitMs)
            {
                MessageLoop.Pump(); // deliver out-of-context WinEvents on their installing thread
                if (!InFlight()) finished ??= clock.ElapsedMilliseconds;
                if (Lost() || Desktops.OnCurrent(h) || Desktops.WindowDesktop(h) != source)
                {
                    changed = true;
                    break;
                }
                if (finished.HasValue && clock.ElapsedMilliseconds - finished >= SettleMs)
                {
                    status = "guarded";
                    break;
                }
                Thread.Sleep(25);
            }
        }
        finally
        {
            // A destroyed HWND can be reused. Restore only the windows we disabled.
            // A new owned popup can be modeless. Dropping the marker without undoing
            // our disable would leave the app unusable even after the popup closes.
            held.Reverse();
            foreach (var w in held)
            {
                if (GetProp(w, Marker) != marker) continue;
                if (w == h && Popup(h) is var p && p != IntPtr.Zero && !OwnedTool(h, p)) changed = true;
                if (!KeepEnabled(w) && GetWindowThreadProcessId(w, out uint owner) != 0 && owner == pid && !IsWindowEnabled(w))
                {
                    EnableWindow(w, true);
                    if (GetProp(w, Marker) == marker && !IsWindowEnabled(w)) changed = true;
                }
                if (w == h && addedStyle != 0 && GetProp(h, Marker) == marker)
                {
                    var now = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                    SetWindowLongPtr(h, GWL_EXSTYLE, (IntPtr)(now & ~addedStyle));
                    if ((GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & addedStyle) != 0) changed = true;
                }
                RemoveProp(w, Marker);
            }
            MessageLoop.Pump();
            UnhookWinEvent(hook);
            GC.KeepAlive(onFront);
        }
        // A user arriving on this desktop gets the app back immediately.
        // Keep only the move mutex until the outstanding call has returned.
        while (changed && clock.ElapsedMilliseconds < LimitMs && InFlight()) Thread.Sleep(25);
        if (IsWindow(h) && Desktops.WindowDesktop(h) != source) changed = true;
        output.WriteLine(raised ? "foreground_changed" : changed ? "target_changed" : status);
        return 0;
    }
}
