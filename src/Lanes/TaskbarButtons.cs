using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// An app as the taskbar groups its windows: the id Windows gives it (see AppIds) and its name.
sealed record AppRef(string Id, string Name);

// Where each app's button is on the taskbar, and its windows: a minimized window flies into its
// app's button, and a click on the button of an app with several windows shows them (or brings a
// minimized one back) instead of Windows' own answer. Windows draws its taskbar itself; which
// button is where, Lanes reads through native COM UI Automation (each button's "Appid: ..." and
// place) in a single cached query whenever the pointer comes over the taskbar, on a thread of its
// own. A low-level mouse hook on another thread tells when the pointer is there, and takes those
// clicks (a click with Shift, Ctrl or Alt, a middle or right click, still go to Windows).
sealed class TaskbarButtons : IDisposable
{
    public sealed record Button(AppRef App, RECT Rect, IntPtr[] Windows);

    // A click on a button Lanes takes, as the mouse button goes down.
    public Action<Button>? Clicked;
    bool _pressed;

    volatile Button[] _buttons = Array.Empty<Button>();
    volatile RECT[] _bars = Array.Empty<RECT>();
    long _readAt;
    int _reading;
    bool _failed;
    volatile bool _stopped;
    readonly AutoResetEvent _read = new(true);
    IntPtr _hook;
    HookProc? _proc;
    uint _hookThreadId;

    public TaskbarButtons()
    {
        var reader = new Thread(ReadLoop) { IsBackground = true, Name = "taskbar buttons" };
        reader.SetApartmentState(ApartmentState.STA);
        reader.Start();
        new Thread(HookLoop) { IsBackground = true, Name = "taskbar pointer" }.Start();
    }

    public void Dispose()
    {
        _stopped = true;
        _read.Set();
        uint tid = _hookThreadId;
        if (tid != 0) PostThreadMessage(tid, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
    }

    // ---------- the pointer ----------

    void HookLoop()
    {
        _hookThreadId = GetCurrentThreadId();
        _proc = OnMouse;
        _hook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) { Log.Write("taskbar: no mouse hook"); return; }
        while (MessageLoop.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            MessageLoop.TranslateMessage(ref msg);
            MessageLoop.DispatchMessage(ref msg);
        }
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    IntPtr OnMouse(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            int m = (int)wParam;
            POINT pt;
            unsafe { pt = ((MSLLHOOKSTRUCT*)lParam)->Pt; }
            if (m == WM_MOUSEMOVE) Near(pt);
            // Answered as the button goes down, which saves the time it is held: Windows' own
            // answer would only come as it is let go, but Lanes' takes a moment to show.
            else if (m == WM_LBUTTONDOWN && Taken(pt) is { } b)
            {
                _pressed = true;
                Clicked?.Invoke(b);
                return 1;
            }
            else if (m == WM_LBUTTONUP && _pressed)
            {
                _pressed = false;
                return 1;
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    // The button under the pointer, if Lanes answers a click on it: its app has several windows,
    // or one that is minimized.
    Button? Taken(POINT pt)
    {
        if (Clicked == null || !InAny(_bars, pt) || GetAsyncKeyState(0x10) < 0 || GetAsyncKeyState(0x11) < 0 || GetAsyncKeyState(0x12) < 0) return null;
        var buttons = _buttons;
        Button? b = null;
        for (int i = 0; i < buttons.Length; i++)
            if (Inside(buttons[i].Rect, pt)) { b = buttons[i]; break; }
        if (b == null || !OverTaskbar(pt)) return null;
        int live = 0;
        IntPtr first = IntPtr.Zero;
        for (int i = 0; i < b.Windows.Length; i++)
            if (IsWindow(b.Windows[i])) { if (live == 0) first = b.Windows[i]; live++; }
        return live >= 2 || (live == 1 && IsIconic(first)) ? b : null;
    }

    // The button of an app with windows at a point of the screen, as last read (the taskbar may
    // be under Lanes' overlay there).
    public Button? At(POINT pt)
    {
        var buttons = _buttons;
        for (int i = 0; i < buttons.Length; i++)
        {
            var b = buttons[i];
            if (!Inside(b.Rect, pt)) continue;
            for (int j = 0; j < b.Windows.Length; j++)
                if (IsWindow(b.Windows[j])) return b;
        }
        return null;
    }

    static bool InAny(RECT[] rects, POINT pt)
    {
        for (int i = 0; i < rects.Length; i++)
            if (Inside(rects[i], pt)) return true;
        return false;
    }

    static bool Inside(RECT r, POINT pt) => pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom;

    // Whether the taskbar itself is under the pointer: not a full-screen window lying over it,
    // nor the overview.
    static bool OverTaskbar(POINT pt) => IsTaskbarClass(GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */));

    // The pointer came over the taskbar: its buttons are read again, unless they just were (and
    // once a minute anyway, in case the taskbar itself has moved).
    void Near(POINT pt)
    {
        long since = Environment.TickCount64 - Interlocked.Read(ref _readAt);
        if (_reading == 1 || since < 1500) return;
        if (since < 60_000 && (!InAny(_bars, pt) || !OverTaskbar(pt))) return;
        Interlocked.Exchange(ref _readAt, Environment.TickCount64);
        _read.Set();
    }

    // ---------- the buttons (native COM UIAutomationCore, no WPF) ----------

    static readonly string[] TrayClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    void ReadLoop()
    {
        using var uia = NativeUia.TryCreate();
        bool first = true;
        while (!_stopped)
        {
            _read.WaitOne();
            if (_stopped) break;
            Interlocked.Exchange(ref _reading, 1);
            long t0 = Environment.TickCount64;
            try
            {
                _buttons = Read(uia);
                if (first) Log.Write($"taskbar: {_buttons.Length} buttons read in {Environment.TickCount64 - t0} ms; app ids {AppIds.Source}");
                first = false;
            }
            catch (Exception e)
            {
                if (!_failed) Log.Write($"taskbar buttons: {e.Message}");
                _failed = true;
            }
            Interlocked.Exchange(ref _readAt, Environment.TickCount64);
            Interlocked.Exchange(ref _reading, 0);
        }
        _read.Dispose();
    }

    Button[] Read(NativeUia? uia)
    {
        var found = new List<(string Id, string Name, RECT Rect)>();
        var bars = new List<RECT>();
        foreach (var cls in TrayClasses)
            for (IntPtr h = IntPtr.Zero; (h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero;)
            {
                if (!IsWindowVisible(h)) continue;
                bars.Add(Frame(h));
                uia?.ReadTaskbarButtons(h, found);
            }
        _bars = bars.ToArray();
        var windows = AppWindows.All();
        AppIds.Prune();
        var result = new Button[found.Count];
        for (int i = 0; i < found.Count; i++)
        {
            var b = found[i];
            var app = new AppRef(b.Id, TaskbarNames.App(b.Name));
            var matched = new List<IntPtr>();
            for (int j = 0; j < windows.Count; j++)
                if (AppIds.Is(windows[j], app)) matched.Add(windows[j]);
            result[i] = new Button(app, b.Rect, matched.ToArray());
        }
        return result;
    }

    // The button of `window`'s app, as last read.
    public Button? Of(IntPtr window)
    {
        var buttons = _buttons;
        for (int i = 0; i < buttons.Length; i++)
            if (AppIds.Is(window, buttons[i].App)) return buttons[i];
        return null;
    }

    // Direct COM calls into UIAutomationCore.dll (IUIAutomation / FindAllBuildCache with
    // AutomationElementMode_None): avoids loading WPF and frees every COM interface deterministically.
    sealed unsafe class NativeUia : IDisposable
    {
        static readonly Guid ClsidCUIAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
        static readonly Guid IidIUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
        const int UIA_BoundingRectanglePropertyId = 30001;
        const int UIA_NamePropertyId = 30005;
        const int UIA_AutomationIdPropertyId = 30011;
        const int UIA_ClassNamePropertyId = 30012;
        const int TreeScope_Descendants = 4;
        const int AutomationElementMode_None = 0;

        IntPtr _uia, _cond, _cache;

        NativeUia(IntPtr uia, IntPtr cond, IntPtr cache) { _uia = uia; _cond = cond; _cache = cache; }

        public static NativeUia? TryCreate()
        {
            Guid clsid = ClsidCUIAutomation, iid = IidIUIAutomation;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 1 /* CLSCTX_INPROC_SERVER */, ref iid, out IntPtr uia) != 0 || uia == IntPtr.Zero)
                return null;
            IntPtr cond = IntPtr.Zero, cache = IntPtr.Zero;
            IntPtr bstr = Marshal.StringToBSTR("Taskbar.TaskListButtonAutomationPeer");
            try
            {
                var vtbl = *(void***)uia;
                var v = new Variant { Vt = 8 /* VT_BSTR */, Ptr = bstr };
                // slot 23: IUIAutomation::CreatePropertyCondition
                var createCond = (delegate* unmanaged[Stdcall]<IntPtr, int, Variant, IntPtr*, int>)vtbl[23];
                if (createCond(uia, UIA_ClassNamePropertyId, v, &cond) != 0 || cond == IntPtr.Zero) return null;
                // slot 20: IUIAutomation::CreateCacheRequest
                var createCache = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtbl[20];
                if (createCache(uia, &cache) != 0 || cache == IntPtr.Zero) return null;
                var cv = *(void***)cache;
                // slot 3: IUIAutomationCacheRequest::AddProperty
                var addProp = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)cv[3];
                if (addProp(cache, UIA_AutomationIdPropertyId) != 0
                    || addProp(cache, UIA_NamePropertyId) != 0
                    || addProp(cache, UIA_BoundingRectanglePropertyId) != 0) return null;
                // slot 11: IUIAutomationCacheRequest::put_AutomationElementMode(None)
                var setMode = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)cv[11];
                setMode(cache, AutomationElementMode_None);
                var result = new NativeUia(uia, cond, cache);
                uia = cond = cache = IntPtr.Zero;
                return result;
            }
            finally
            {
                Marshal.FreeBSTR(bstr);
                if (cache != IntPtr.Zero) Marshal.Release(cache);
                if (cond != IntPtr.Zero) Marshal.Release(cond);
                if (uia != IntPtr.Zero) Marshal.Release(uia);
            }
        }

        public void ReadTaskbarButtons(IntPtr hwnd, List<(string Id, string Name, RECT Rect)> dest)
        {
            if (_uia == IntPtr.Zero) return;
            IntPtr root = IntPtr.Zero, arr = IntPtr.Zero;
            try
            {
                var uvtbl = *(void***)_uia;
                // slot 6: IUIAutomation::ElementFromHandle
                var fromHandle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)uvtbl[6];
                if (fromHandle(_uia, hwnd, &root) != 0 || root == IntPtr.Zero) return;

                var evtbl = *(void***)root;
                // slot 8: IUIAutomationElement::FindAllBuildCache
                var findAll = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr, IntPtr*, int>)evtbl[8];
                if (findAll(root, TreeScope_Descendants, _cond, _cache, &arr) != 0 || arr == IntPtr.Zero) return;

                var avtbl = *(void***)arr;
                // slot 3: IUIAutomationElementArray::get_Length, slot 4: GetElement
                var getLen = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)avtbl[3];
                var getElem = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)avtbl[4];
                int len = 0;
                if (getLen(arr, &len) != 0 || len <= 0) return;

                for (int i = 0; i < len; i++)
                {
                    IntPtr elem = IntPtr.Zero;
                    if (getElem(arr, i, &elem) != 0 || elem == IntPtr.Zero) continue;
                    try
                    {
                        var iv = *(void***)elem;
                        // slot 61: get_CachedAutomationId, slot 55: get_CachedName, slot 75: get_CachedBoundingRectangle
                        var getId = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)iv[61];
                        var getName = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)iv[55];
                        var getRect = (delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)iv[75];

                        IntPtr idBstr = IntPtr.Zero, nameBstr = IntPtr.Zero;
                        try
                        {
                            if (getId(elem, &idBstr) != 0 || idBstr == IntPtr.Zero) continue;
                            string id = Marshal.PtrToStringBSTR(idBstr);
                            if (!id.StartsWith("Appid: ", StringComparison.Ordinal)) continue;
                            RECT r = default;
                            if (getRect(elem, &r) != 0 || r.Right <= r.Left || r.Bottom <= r.Top) continue;
                            string name = getName(elem, &nameBstr) == 0 && nameBstr != IntPtr.Zero ? Marshal.PtrToStringBSTR(nameBstr) : "";
                            dest.Add((id[7..], name, r));
                        }
                        finally
                        {
                            if (idBstr != IntPtr.Zero) Marshal.FreeBSTR(idBstr);
                            if (nameBstr != IntPtr.Zero) Marshal.FreeBSTR(nameBstr);
                        }
                    }
                    finally { Marshal.Release(elem); }
                }
            }
            finally
            {
                if (arr != IntPtr.Zero) Marshal.Release(arr);
                if (root != IntPtr.Zero) Marshal.Release(root);
            }
        }

        public void Dispose()
        {
            if (_cache != IntPtr.Zero) { Marshal.Release(_cache); _cache = IntPtr.Zero; }
            if (_cond != IntPtr.Zero) { Marshal.Release(_cond); _cond = IntPtr.Zero; }
            if (_uia != IntPtr.Zero) { Marshal.Release(_uia); _uia = IntPtr.Zero; }
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        struct Variant
        {
            [FieldOffset(0)] public ushort Vt;
            [FieldOffset(8)] public IntPtr Ptr;
        }

        [DllImport("ole32.dll")]
        static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, uint ctx, ref Guid iid, out IntPtr obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public POINT Pt; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT pt);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint thread, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}

// The id Windows groups an app's windows by on the taskbar ("Chrome", "Telegram.TelegramDesktop",
// or the program's path), from the shell's own resolver, the one the taskbar uses (not in the
// Windows SDK; the same since Windows 8). Without it, an app's windows go by its name.
static class AppIds
{
    [ThreadStatic] static IApplicationResolver? _resolver;
    [ThreadStatic] static bool _tried;
    static readonly ConcurrentDictionary<IntPtr, (uint Pid, string Id)> Known = new();
    public static string Source = "not asked yet";

    public static string? Of(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (Known.TryGetValue(hwnd, out var k) && k.Pid == pid) return k.Id;
        if (!_tried)
        {
            _tried = true;
            try
            {
                _resolver = (IApplicationResolver)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("660B90C8-73A9-4B58-8CAE-355B7F55341B"))!)!;
                Source = "from the shell";
            }
            catch (Exception e) { Source = $"by name (no resolver: {e.Message})"; }
        }
        if (_resolver == null || _resolver.GetAppIDForWindow(hwnd, out var p, out _, out _, out _) != 0 || p == IntPtr.Zero) return null;
        string id = Marshal.PtrToStringUni(p) ?? "";
        Marshal.FreeCoTaskMem(p);
        Known[hwnd] = (pid, id);
        return id;
    }

    public static void Prune()
    {
        if (Known.Count <= 128) return;
        foreach (var kv in Known)
            if (!IsWindow(kv.Key)) Known.TryRemove(kv.Key, out _);
    }

    // Whether a window is one of the app's.
    public static bool Is(IntPtr hwnd, AppRef app) =>
        Of(hwnd) is { } id ? string.Equals(id, app.Id, StringComparison.OrdinalIgnoreCase) : TaskbarNames.Same(app.Name, AppWindows.AppName(hwnd));

    [ComImport, Guid("DE25675A-72DE-44B4-9373-05170450C140"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IApplicationResolver
    {
        [PreserveSig] int GetAppIDForShortcut(IntPtr item, out IntPtr appId);
        [PreserveSig] int GetAppIDForShortcutObject(IntPtr link, IntPtr item, out IntPtr appId);
        [PreserveSig] int GetAppIDForWindow(IntPtr hwnd, out IntPtr appId, out int pinningPrevented, out int explicitAppId, out int embeddedShortcutValid);
    }
}
