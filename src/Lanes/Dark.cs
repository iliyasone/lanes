using System.Runtime.InteropServices;
using static Lanes.Native;

namespace Lanes;

// The brightness keys' last step down (see BrightnessKeys): black over the main screen, in front
// of the other topmost windows, on every desktop; clicks pass through it and screenshots leave it
// out, so Lanes' pictures of the desktops stay as they are. Cloaked while the screen is on.
sealed class Dark : NativeWindow
{
    public Dark()
    {
        CreateHandle(new CreateParams
        {
            Caption = "Lanes dark",
            Style = unchecked((int)WS_POPUP),
            ExStyle = (int)(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE),
            Width = 1,
            Height = 1,
        });
        SetLayeredWindowAttributes(Handle, 0, 255, 2 /* LWA_ALPHA */);
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
        Cloak(true);
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 1, 1, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void Set(bool on)
    {
        if (on) SetWindowPos(Handle, HWND_TOPMOST, 0, 0, GetSystemMetrics(0 /* SM_CXSCREEN */), GetSystemMetrics(1 /* SM_CYSCREEN */), SWP_NOACTIVATE | SWP_SHOWWINDOW);
        Cloak(!on);
    }

    void Cloak(bool on)
    {
        int v = on ? 1 : 0;
        DwmSetWindowAttribute(Handle, 13 /* DWMWA_CLOAK */, ref v, 4);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0014 /* WM_ERASEBKGND */)
        {
            GetClientRect(Handle, out var r);
            FillRect(m.WParam, ref r, GetStockObject(4 /* BLACK_BRUSH */));
            m.Result = 1;
            return;
        }
        base.WndProc(ref m);
    }

    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);
    [DllImport("gdi32.dll")] static extern IntPtr GetStockObject(int index);
}
