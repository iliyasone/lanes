using System.Runtime.InteropServices;
using Lanes.Core;

namespace Lanes;

// Win+Tab opens Lanes' overview in place of Windows' Task View (and closes it again). A
// low-level keyboard hook on a thread of its own keeps the Tab from Windows; the Start menu,
// which a Win key let go with no other key pressed would open, is held off by a key press that
// means nothing (as PowerToys does). The same hook gives Alt+Tab its keys (see AltTab), and
// takes Win+Ctrl+arrows from Windows, which knows only one row of desktops: Lanes moves along
// your lane with left and right, to the lane above or below with up and down. It also gives
// an Apple keyboard's brightness keys their keys (see BrightnessKeys).
sealed class WinTab : IDisposable
{
    readonly Action _pressed;
    readonly Func<int, bool, bool> _altTab;
    readonly Action<Direction> _arrow;
    readonly Action _arrowsReady;
    IntPtr _hook;
    HookProc? _proc;
    uint _threadId;
    bool _taken;
    int _arrowTaken;

    public WinTab(Action pressed, Func<int, bool, bool> altTab, Action<Direction> arrow, Action arrowsReady)
    {
        _pressed = pressed;
        _altTab = altTab;
        _arrow = arrow;
        _arrowsReady = arrowsReady;
        new Thread(HookLoop) { IsBackground = true, Name = "win+tab" }.Start();
    }

    public void Dispose()
    {
        uint tid = _threadId;
        if (tid != 0) PostThreadMessage(tid, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
    }

    void HookLoop()
    {
        _threadId = GetCurrentThreadId();
        _proc = OnKey;
        _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _proc, Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) { Log.Write("win+tab: no keyboard hook"); return; }
        while (MessageLoop.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            MessageLoop.TranslateMessage(ref msg);
            MessageLoop.DispatchMessage(ref msg);
        }
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    IntPtr OnKey(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && _altTab(Marshal.ReadInt32(lParam), (int)wParam is 0x0100 or 0x0104)) return 1;
        if (code >= 0 && Arrow(Marshal.ReadInt32(lParam), (int)wParam is 0x0100 or 0x0104)) return 1;
        if (code >= 0 && BrightnessKeys.OnKey(Marshal.ReadInt32(lParam), (int)wParam is 0x0100 or 0x0104, (Marshal.ReadInt32(lParam, 8) & 0x10 /* LLKHF_INJECTED */) != 0)) return 1;
        if (code >= 0 && Marshal.ReadInt32(lParam) == 0x09 /* VK_TAB */)
        {
            bool down = (int)wParam is 0x0100 or 0x0104;
            if (down && Held(0x5B, 0x5C) && !Held(0x10) && !Held(0x11) && !Held(0x12))
            {
                if (!_taken)
                {
                    _taken = true;
                    keybd_event(0xE8, 0, 0, IntPtr.Zero);
                    keybd_event(0xE8, 0, 2 /* KEYEVENTF_KEYUP */, IntPtr.Zero);
                    _pressed();
                }
                return 1;
            }
            if (!down && _taken)
            {
                _taken = false;
                return 1;
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    // Win+Ctrl+arrow, without Shift or Alt; held, it repeats. Win or Ctrl going down with the
    // other held lets Lanes take a picture of the screen ahead, as fingers landing do.
    bool Arrow(int vk, bool down)
    {
        // (Here the key's own state is still as before it went down: held means a repeat.)
        if (down && vk is 0x5B or 0x5C or 0xA2 or 0xA3 && !Held(vk) && Held(vk is 0x5B or 0x5C ? new[] { 0xA2, 0xA3 } : new[] { 0x5B, 0x5C }))
        {
            _arrowsReady();
            return false;
        }
        Direction? way = vk switch { 0x25 => Direction.Left, 0x26 => Direction.Up, 0x27 => Direction.Right, 0x28 => Direction.Down, _ => null };
        if (way is not Direction w) return false;
        if (!down)
        {
            if (_arrowTaken != vk) return false;
            _arrowTaken = 0;
            return true;
        }
        if (!Held(0x5B, 0x5C) || !Held(0x11) || Held(0x10) || Held(0x12)) return false;
        if (_arrowTaken == 0)
        {
            // The Start menu stays shut when Win is let go.
            keybd_event(0xE8, 0, 0, IntPtr.Zero);
            keybd_event(0xE8, 0, 2 /* KEYEVENTF_KEYUP */, IntPtr.Zero);
        }
        _arrowTaken = vk;
        _arrow(w);
        return true;
    }

    static bool Held(params int[] keys) => keys.Any(k => GetAsyncKeyState(k) < 0);

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
}
