using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// Cua keeps one transparent window above the application. Windows hides the
// application on a desktop switch, but leaves this unowned tool window up.
// Clip only the layer of the driver this adapter started. A clip survives
// Cua's repeated SWP_SHOWWINDOW and does not reset its pointer or idle timer.
sealed class CuaCursor : IDisposable
{
    readonly uint _driver;
    readonly object _gate = new();
    readonly Thread _thread;
    AgentTarget? _target;
    IntPtr _layer, _cover;
    bool _clipped;
    volatile uint _threadId;
    volatile bool _stopping;

    public CuaCursor(int driver)
    {
        _driver = (uint)driver;
        _thread = new Thread(Watch) { IsBackground = true, Name = "Cua desktop visibility" };
        _thread.Start();
    }

    public void Follow(AgentTarget? target)
    {
        lock (_gate)
        {
            _target = target;
            Refresh();
        }
    }

    // The full-screen Lanes overlay covers the desktop during a gesture and
    // in the overview. The overview reads the cursor with PrintWindow, which
    // also obeys a window region. Let it see the uncut picture while covered.
    bool BehindLanes()
    {
        const uint style = WS_EX_NOREDIRECTIONBITMAP | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        if (_cover == IntPtr.Zero || !IsWindow(_cover))
        {
            _cover = IntPtr.Zero;
            while ((_cover = FindWindowEx(IntPtr.Zero, _cover, null, "Lanes")) != IntPtr.Zero)
                if ((GetWindowLongPtr(_cover, GWL_EXSTYLE).ToInt64() & style) == style) break;
        }
        return _cover != IntPtr.Zero && IsWindowVisible(_cover) &&
            DwmGetWindowAttribute(_cover, DWMWA_CLOAKED, out int cloak, 4) == 0 && cloak == 0;
    }

    bool Ours(IntPtr layer) => layer != IntPtr.Zero &&
        GetWindowThreadProcessId(layer, out uint pid) != 0 && pid == _driver && ClassName(layer) == AgentWindows.Class;

    void Refresh()
    {
        if (_target == null && !_clipped) return;
        if (!Ours(_layer))
        {
            _layer = IntPtr.Zero;
            _clipped = false;
            while ((_layer = FindWindowEx(IntPtr.Zero, _layer, AgentWindows.Class, null)) != IntPtr.Zero)
                if (Ours(_layer)) break;
            if (_layer == IntPtr.Zero) return;
        }
        bool clip = false;
        if (_target is { } target)
        {
            var h = (IntPtr)target.Window;
            bool valid = GetWindowThreadProcessId(h, out uint pid) != 0 && pid == target.Pid && IsWindowVisible(h);
            bool away = valid && Cloaked(h);
            clip = !AgentCursors.ShowLayer(valid, IsIconic(h), away, away && BehindLanes());
        }
        if (clip == _clipped || !Ours(_layer)) return;
        var region = clip ? CreateRectRgn(0, 0, 0, 0) : IntPtr.Zero;
        if (clip && region == IntPtr.Zero) return;
        if (SetWindowRgn(_layer, region, true) != 0) _clipped = clip; // Windows owns the region.
        else if (region != IntPtr.Zero) DeleteObject(region);
    }

    void Changed(IntPtr hook, uint ev, IntPtr window, int obj, int child, uint thread, uint time)
    {
        if (window == IntPtr.Zero || obj != 0 || child != 0) return;
        lock (_gate)
        {
            if (_target is not { } target) return;
            if (window == (IntPtr)target.Window || window == _cover || window == _layer ||
                _cover == IntPtr.Zero && ev == 0x8018 || ev == 0x8002 && Ours(window))
                Refresh();
        }
    }

    void Watch()
    {
        MessageLoop.PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        _threadId = GetCurrentThreadId();
        WinEvent changed = Changed;
        // Shell cloak/uncloak, minimize/restore, destroy/show/hide.
        var hooks = new[] { Hook(0x8017, 0x8018), Hook(0x16, 0x17), Hook(0x8001, 0x8003) };
        IntPtr Hook(uint first, uint last) => SetWinEventHook(first, last, IntPtr.Zero, changed, 0, 0, 0);
        try
        {
            lock (_gate) Refresh();
            while (!_stopping && MessageLoop.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                MessageLoop.DispatchMessage(ref msg);
        }
        finally
        {
            foreach (var hook in hooks) if (hook != IntPtr.Zero) UnhookWinEvent(hook);
            GC.KeepAlive(changed);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        if (_threadId != 0) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1000);
    }

    delegate void WinEvent(IntPtr hook, uint ev, IntPtr window, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEvent callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, int msg, IntPtr wp, IntPtr lp);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr window, IntPtr region, bool redraw);
}
