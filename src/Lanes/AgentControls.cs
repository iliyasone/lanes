using System.Runtime.InteropServices;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// Unlike the shell's UI Automation view, EnumChildWindows still sees native
// controls when the window is on a different desktop. Only two typed actions
// on plain Win32 controls are exposed. No arbitrary messages, handles or keys.
static class AgentControls
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr Send(IntPtr window, uint message, IntPtr wparam, IntPtr lparam, uint flags,
        uint timeout, out IntPtr result);

    public static List<IntPtr> Children(IntPtr parent)
    {
        var children = new List<IntPtr>();
        EnumChildWindows(parent, (child, _) => { children.Add(child); return true; }, IntPtr.Zero);
        return children;
    }

    static string? Action(IntPtr control)
    {
        long style = GetWindowLongPtr(control, GWL_STYLE).ToInt64();
        return ClassName(control).ToUpperInvariant() switch
        {
            "BUTTON" when (style & 15) is 0 or 1 => "click", // BS_PUSHBUTTON / BS_DEFPUSHBUTTON
            "EDIT" when (style & 0x820) == 0 => "set_value", // exclude passwords and read-only fields
            _ => null
        };
    }

    static bool Belongs(IntPtr h, IntPtr c, uint pid) => h != IntPtr.Zero && IsChild(h, c)
        && IsWindowVisible(c) && GetWindowThreadProcessId(c, out uint p) != 0 && p == pid;

    public static bool Eligible(IntPtr h, IntPtr c, uint pid)
    {
        if (!Belongs(h, c, pid) || Action(c) == null) return false;
        for (var w = c; w != IntPtr.Zero; w = GetAncestor(w, 1 /* GA_PARENT */))
        {
            if (!IsWindowEnabled(w)) return false;
            if (w == h) return true;
        }
        return false;
    }

    static unsafe string Caption(IntPtr button)
    {
        char* text = stackalloc char[256];
        if (Send(button, 0x000D /* WM_GETTEXT */, 256, (IntPtr)text, 0x22, 80, out var count) == IntPtr.Zero)
            return "";
        return new string(text, 0, Math.Clamp((int)count, 0, 255));
    }

    public static object List(IntPtr h, uint pid, Guid desktop)
    {
        AgentDesktops.Read();
        AgentDesktops.Verify(h, pid, desktop);
        if (Desktops.OnCurrent(h)) throw new InvalidOperationException("Use Cua on the current desktop.");
        var controls = new List<object>();
        foreach (var c in Children(h))
        {
            if (!Eligible(h, c, pid) || !GetWindowRect(c, out var rect)) continue;
            string? action = Action(c);
            controls.Add(new { control_id = c.ToInt64(), action, label = action == "click" ? Caption(c) : null,
                x = rect.Left, y = rect.Top, width = rect.Right - rect.Left, height = rect.Bottom - rect.Top });
        }
        return new { controls };
    }

    public static unsafe object Act(IntPtr h, uint pid, Guid desktop, IntPtr c, string action, string? value)
    {
        if (!Eligible(h, c, pid) || Action(c) != action || action == "click" && value != null ||
            action == "set_value" && (value == null || value.Length > 16384 || value.Contains('\0')))
            throw new InvalidOperationException("Use an available push button or a writable plain text field from lanes_controls.");
        var guard = BackgroundWindow.Acquire(new AgentTarget(pid, h.ToInt64()), c, desktop)
            ?? throw new InvalidOperationException("Cannot protect the control.");
        using (guard)
        {
            if (!guard.Holds(h) || !guard.Holds(c) || !Belongs(h, c, pid) || Action(c) != action ||
                Desktops.WindowDesktop(h) != desktop || Desktops.OnCurrent(h))
                throw new InvalidOperationException("Control changed. Refresh lanes_controls.");
            fixed (char* text = value)
            {
                uint message = action == "click" ? 0x00F5u /* BM_CLICK */ : 0x000Cu /* WM_SETTEXT */;
                if (Send(c, message, IntPtr.Zero, (IntPtr)text, 0x22, 500, out IntPtr result) == IntPtr.Zero
                    || action == "set_value" && result == IntPtr.Zero)
                    throw new InvalidOperationException("Delivery uncertain. Check state before retrying.");
            }
        }
        if (guard.Status != "guarded")
            throw new InvalidOperationException($"Window status {guard.Status}. Check state before retrying.");
        return new { control_id = c.ToInt64(), action, sent = true, status = guard.Status };
    }
}
