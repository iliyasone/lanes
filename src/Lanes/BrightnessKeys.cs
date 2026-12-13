using System.Collections.Concurrent;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using Lanes.Core;

namespace Lanes;

// The brightness keys of an Apple keyboard (F1 and F2, with the small and the big sun) dim and
// brighten the screen as on a Mac, in sixteen steps down to off. Windows' lowest brightness still
// shows the picture, so the last step down covers the screen with black, as a Mac turns its
// screen off (Dark). The keyboard tells its Fn key only to a Mac, and Windows tells a keyboard
// hook no more than the key, not which keyboard sent it (it reports the keyboard only after the
// hook has let the key through), so F1 and F2 without Ctrl, Shift, Alt or Win are taken from
// every keyboard while an Apple keyboard is plugged in. The screen's brightness is set through
// WMI, as Settings does, on a thread of its own: it takes tens of milliseconds, too long for the
// hook.
static class BrightnessKeys
{
    static readonly BlockingCollection<int> Presses = new();
    static readonly Dictionary<IntPtr, bool> Apple = new();
    static volatile bool _works;
    static int _taken;

    // Covers the screen with black, or takes the black away (on the engine thread).
    static Action<bool> _dark = _ => { };

    public static void Start(Action<bool> dark)
    {
        _dark = dark;
        new Thread(Work) { IsBackground = true, Name = "brightness" }.Start();
    }

    // From the keyboard hook: whether the key is taken. A taken press has its release taken too.
    public static bool OnKey(int vk, bool down, bool injected)
    {
        if (vk is not (0x70 or 0x71) /* F1, F2 */) return false;
        if (!down)
        {
            if (_taken != vk) return false;
            _taken = 0;
            return true;
        }
        if (_taken != vk && (!_works || injected || Held(0x10, 0x11, 0x12, 0x5B, 0x5C) || !AppleKeyboardIn())) return false;
        // Held, it repeats, as on a Mac.
        _taken = vk;
        Presses.Add(vk == 0x70 ? -1 : 1);
        return true;
    }

    static void Work()
    {
        int level = Read() ?? -1;
        _works = level >= 0;
        Log.Write(_works ? $"brightness keys: screen at {level}" : "brightness keys: Windows cannot set this screen's brightness, F1 and F2 stay as they are");
        if (!_works) return;
        long readAt = Environment.TickCount64;
        foreach (int first in Presses.GetConsumingEnumerable())
        {
            // The slider in Settings may have moved since the last press (off, only up).
            if (Environment.TickCount64 - readAt > 2000 && Read() is int now && (level != Brightness.Off || now > 0))
            {
                if (level == Brightness.Off) _dark(false);
                level = now;
            }
            int was = level;
            level = Brightness.Next(level, first);
            // Presses that came while the last one was being set go at once.
            while (Presses.TryTake(out int next)) level = Brightness.Next(level, next);
            if (level == Brightness.Off)
            {
                if (was != Brightness.Off) _dark(true);
                if (was > 0) Set(0);
            }
            else
            {
                if (was == Brightness.Off) _dark(false);
                if (level != was) Set(level);
            }
            if (level != was) Log.Write($"brightness: {(level == Brightness.Off ? "off" : level)}");
            readAt = Environment.TickCount64;
        }
    }

    static int? Read()
    {
        try
        {
            using var search = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE");
            foreach (var o in search.Get()) using (o) return Convert.ToInt32(o["CurrentBrightness"]);
        }
        catch (Exception e) { Log.Write($"brightness: {e.Message}"); }
        return null;
    }

    static void Set(int level)
    {
        try
        {
            using var search = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE");
            foreach (ManagementObject o in search.Get()) using (o) o.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)level });
        }
        catch (Exception e) { Log.Write($"brightness {level}: {e.Message}"); }
    }

    // Whether a keyboard Windows knows now is an Apple one; each keyboard's name is read once.
    static bool AppleKeyboardIn()
    {
        uint count = 0, size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        if (GetRawInputDeviceList(null, ref count, size) != 0 || count == 0) return false;
        var list = new RAWINPUTDEVICELIST[count];
        count = GetRawInputDeviceList(list, ref count, size);
        if (count == uint.MaxValue) return false;
        for (int i = 0; i < count; i++)
        {
            if (list[i].Type != 1 /* RIM_TYPEKEYBOARD */) continue;
            var device = list[i].Device;
            if (!Apple.TryGetValue(device, out bool apple))
            {
                if (Apple.Count >= 64) Apple.Clear();
                uint length = 0;
                GetRawInputDeviceInfo(device, 0x20000007 /* RIDI_DEVICENAME */, null, ref length);
                var name = new StringBuilder((int)length + 1);
                GetRawInputDeviceInfo(device, 0x20000007, name, ref length);
                Apple[device] = apple = Brightness.IsAppleKeyboard(name.ToString());
            }
            if (apple) return true;
        }
        return false;
    }

    static bool Held(params int[] keys) => keys.Any(k => GetAsyncKeyState(k) < 0);

    [StructLayout(LayoutKind.Sequential)] struct RAWINPUTDEVICELIST { public IntPtr Device; public uint Type; }
    [DllImport("user32.dll")] static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? list, ref uint count, uint size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, StringBuilder? data, ref uint size);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
}
