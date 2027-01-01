using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using static Lanes.Native;

namespace Lanes;

// For the demo run: a stand-in for the window Cua Driver draws its agents' cursors in, with one
// orange cursor, kept right over the window its agent works in as the driver's own is.
sealed class DemoAgent : IDisposable
{
    delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS { public uint Style; public WndProc Proc; public int ClsExtra, WndExtra; public IntPtr Instance, Icon, Cursor, Background; public string? Menu; public string Name; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd, int cmd);

    static readonly WndProc Proc = DefWindowProc;
    readonly IntPtr _window;
    readonly Rectangle _screen = Screen.PrimaryScreen!.Bounds;

    public DemoAgent()
    {
        var c = new WNDCLASS { Proc = Proc, Name = AgentWindows.Class };
        RegisterClass(ref c);
        _window = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, AgentWindows.Class, "", WS_POPUP,
            _screen.X, _screen.Y, _screen.Width, _screen.Height, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    // The agent works in this window, its cursor's tip at `tip` on the screen.
    public void Work(IntPtr window, Point tip)
    {
        using var bmp = new Bitmap(_screen.Width, _screen.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TranslateTransform(tip.X - _screen.X, tip.Y - _screen.Y);
            using var arrow = new GraphicsPath();
            arrow.AddPolygon(new PointF[] { new(0, 0), new(22, 9), new(12, 13), new(8, 23) });
            using var pen = new Pen(Color.White, 5) { LineJoin = LineJoin.Round };
            using var fill = new SolidBrush(Color.FromArgb(255, 138, 61));
            g.DrawPath(pen, arrow);
            g.FillPath(fill, arrow);
        }
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), dib = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, dib);
        var at = new POINT { X = _screen.X, Y = _screen.Y };
        var size = new SIZE { Cx = _screen.Width, Cy = _screen.Height };
        var from = new POINT();
        var blend = new BLENDFUNCTION { SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
        UpdateLayeredWindow(_window, screen, ref at, ref size, mem, ref from, 0, ref blend, 2 /* ULW_ALPHA */);
        SelectObject(mem, old);
        DeleteObject(dib);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
        AgentWindows.Bind(_window, window, (uint)Environment.ProcessId);
        SetWindowPos(_window, GetWindow(window, 3 /* GW_HWNDPREV */), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void Dispose() => DestroyWindow(_window);
}
