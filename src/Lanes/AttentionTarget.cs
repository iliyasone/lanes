using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// The tray only animates an existing desktop. The ordinary, unelevated
// adapter checks the window again on arrival and asks Windows for focus.
readonly record struct AttentionTarget(IntPtr Window, uint Pid, Guid Desktop)
{
    public bool Present => Desktop != Guid.Empty && GetWindowThreadProcessId(Window, out uint pid) != 0 &&
        pid == Pid && IsWindowVisible(Window) && AppWindows.IsAppKind(Window) && !BackgroundWindow.IsHeld(Window) &&
        Desktops.WindowDesktop(Window) == Desktop && Desktops.CanMove(Window);

    IntPtr Recipient()
    {
        if (IsWindowEnabled(Window)) return Window;
        var dialog = GetLastActivePopup(Window);
        if (IsWindowVisible(dialog) && IsWindowEnabled(dialog) && GetAncestor(dialog, GA_ROOTOWNER) == Window &&
            GetWindowThreadProcessId(dialog, out uint pid) != 0 && pid == Pid) return dialog;
        throw new InvalidOperationException("The window is busy. Check lanes_layout before requesting attention.");
    }

    public object Show(AgentAttention note)
    {
        var desk = AgentDesktops.Read().Find(Desktop);
        if (desk == null || !Present) throw new InvalidOperationException("Target changed. Refresh lanes_layout.");
        _ = Recipient();
        using var gate = new Mutex(true, @"Local\Lanes.Attention", out bool acquired);
        if (!acquired) throw new InvalidOperationException("Another handoff is in progress.");
        try
        {
            var overlay = Overlay.Find();
            if (overlay == IntPtr.Zero || Overlay.AttentionMessage == 0)
                throw new InvalidOperationException("The Lanes overlay was not found. Ask in the pinned chat.");
            if (SendMessageTimeout(overlay, Overlay.AttentionMessage, Window, (IntPtr)Pid,
                    0x22 /* ABORTIFHUNG | ERRORONEXIT */, 1200, out var ok) == IntPtr.Zero || ok != 1)
                throw new InvalidOperationException("Lanes is busy or unavailable. Leave focus alone and ask in the pinned chat.");
            for (int i = 0; i < 160; i++)
            {
                if (!Present || !IsWindow(overlay)) break;
                if (Desktops.Current != Desktop || !Cloaked(overlay)) { Thread.Sleep(25); continue; }
                var h = Recipient();
                if (!Desktops.OnCurrent(Window) || !IsIconic(h) && Cloaked(h)) { Thread.Sleep(25); continue; }
                if (GetForegroundWindow() != h) AppWindows.Activate(h);
                for (int j = 0; j < 20 && GetForegroundWindow() != h; j++) Thread.Sleep(20);
                if (!Present || Desktops.Current != Desktop || GetForegroundWindow() != h || Cloaked(h)) break;
                AttentionNotice.ShowFor(h, note);
                return new { window_id = Window.ToInt64(), pid = Pid, desktop = desk.Number,
                    desktop_id = Desktop, foreground = true, thread_title = note.ThreadTitle };
            }
            throw new InvalidOperationException("Handoff not confirmed. Check lanes_layout and ask in the pinned chat.");
        }
        finally { gate.ReleaseMutex(); }
    }
}
