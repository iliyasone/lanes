using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static Lanes.Native;

namespace Lanes;

static class Capture
{
    static readonly ImageCodecInfo? JpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.MimeType == "image/jpeg");

    // Reusable GDI DIB section for Screen() so repeated captures avoid 8 MB VirtualAlloc page faults;
    // released during idle trim so it holds 0 bytes while idle.
    static readonly object DibLock = new();
    static IntPtr _dibDc, _dib, _dibOld, _dibBits;
    static int _dibW, _dibH;

    public static void ReleaseScratch()
    {
        lock (DibLock) FreeDib();
    }

    static void FreeDib()
    {
        if (_dibDc != IntPtr.Zero)
        {
            if (_dibOld != IntPtr.Zero) { SelectObject(_dibDc, _dibOld); _dibOld = IntPtr.Zero; }
            if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; }
            DeleteDC(_dibDc);
            _dibDc = IntPtr.Zero;
        }
        _dibBits = IntPtr.Zero;
        _dibW = _dibH = 0;
    }

    // What is on the screen in this rectangle now. Lanes' own overlay is excluded from capture,
    // so this is always the desktop underneath.
    public static Pixels Screen(RECT area)
    {
        int w = Math.Max(1, area.Width), h = Math.Max(1, area.Height);
        var p = new Pixels(w, h);
        lock (DibLock)
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            try
            {
                if (_dib == IntPtr.Zero || _dibW != w || _dibH != h)
                {
                    FreeDib();
                    _dibDc = CreateCompatibleDC(screen);
                    if (_dibDc != IntPtr.Zero)
                    {
                        var bi = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
                        _dib = CreateDIBSection(_dibDc, ref bi, 0, out _dibBits, IntPtr.Zero, 0);
                        if (_dib != IntPtr.Zero && _dibBits != IntPtr.Zero)
                        {
                            _dibOld = SelectObject(_dibDc, _dib);
                            _dibW = w; _dibH = h;
                        }
                        else FreeDib();
                    }
                }
                if (_dib != IntPtr.Zero && _dibBits != IntPtr.Zero)
                {
                    BitBlt(_dibDc, 0, 0, w, h, screen, area.Left, area.Top, SRCCOPY);
                    unsafe { Buffer.MemoryCopy((void*)_dibBits, (void*)p.Data, (long)w * h * 4, (long)w * h * 4); }
                }
            }
            finally { ReleaseDC(IntPtr.Zero, screen); }
        }
        return p;
    }

    // Compresses a full-screen snapshot to ~150 KB JPEG instead of keeping 8.3 MB raw BGRA in RAM.
    public static byte[] EncodeJpeg(Pixels p, long quality = 92)
    {
        using var bmp = new Bitmap(p.Width, p.Height, p.Width * 4, PixelFormat.Format32bppRgb, p.Data);
        using var ms = new MemoryStream(128 * 1024);
        if (JpegCodec != null)
        {
            using var ep = new EncoderParameters(1);
            using var param = new EncoderParameter(Encoder.Quality, quality);
            ep.Param[0] = param;
            bmp.Save(ms, JpegCodec, ep);
        }
        else bmp.Save(ms, ImageFormat.Jpeg);
        return ms.ToArray();
    }

    public static Pixels? DecodeJpeg(byte[] jpeg)
    {
        try
        {
            using var ms = new MemoryStream(jpeg, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            using var bmp = img is Bitmap b && b.PixelFormat == PixelFormat.Format32bppPArgb
                ? b
                : new Bitmap(img);
            return FromBitmap(bmp);
        }
        catch { return null; }
    }

    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern bool IsHungAppWindow(IntPtr hwnd);

    // A picture of a desktop you are not on: its wallpaper with its windows' own pictures over
    // it, back to front. Windows keeps what each window last showed while its desktop is hidden,
    // and PrintWindow hands that over. A window that hands over nothing (not drawn since it
    // opened) is left out. `wallpaper` is the size of `monitor`.
    public static Pixels Composed(Pixels wallpaper, IReadOnlyList<AppWindow> windows, RECT monitor)
    {
        int mw = monitor.Width, mh = monitor.Height;
        var p = new Pixels(mw, mh);
        unsafe { Buffer.MemoryCopy((void*)wallpaper.Data, (void*)p.Data, (long)mw * mh * 4, (long)mw * mh * 4); }
        DrawWindows(p, windows, monitor);
        return p;
    }

    // The desktop itself on this monitor, wallpaper and icons, without any window: the shell's
    // own window drawn by PrintWindow (about 45 ms on a 1080p screen).
    public static Pixels? Desktop(RECT monitor)
    {
        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero || !GetWindowRect(shell, out var wr) || wr.Width <= 0 || wr.Height <= 0) return null;
        int l = Math.Max(monitor.Left, wr.Left), t = Math.Max(monitor.Top, wr.Top), r = Math.Min(monitor.Right, wr.Right), b = Math.Min(monitor.Bottom, wr.Bottom);
        if (r - l != monitor.Width || b - t != monitor.Height) return null;
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        var bi = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = wr.Width, Height = -wr.Height, Planes = 1, BitCount = 32 };
        IntPtr dib = CreateDIBSection(mem, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        Pixels? p = null;
        if (dib != IntPtr.Zero && bits != IntPtr.Zero)
        {
            IntPtr old = SelectObject(mem, dib);
            if (PrintWindow(shell, mem, 2 /* PW_RENDERFULLCONTENT */))
            {
                p = new Pixels(monitor.Width, monitor.Height);
                unsafe
                {
                    uint* src = (uint*)bits, dst = (uint*)p.Data;
                    for (int y = 0; y < monitor.Height; y++)
                    {
                        uint* from = src + (long)(y + monitor.Top - wr.Top) * wr.Width + (monitor.Left - wr.Left), to = dst + (long)y * monitor.Width;
                        for (int x = 0; x < monitor.Width; x++) to[x] = from[x] | 0xFF000000;
                    }
                }
            }
            SelectObject(mem, old);
            DeleteObject(dib);
        }
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
        return p;
    }

    public delegate void OnPixels(ReadOnlySpan<uint> pixels, int width);

    // A see-through window's own picture, handed to `use` on black.
    public static void OnBlack(IntPtr window, int w, int h, OnPixels use)
    {
        if (w <= 0 || h <= 0 || IsHungAppWindow(window)) return;
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        var bi = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
        IntPtr dib = CreateDIBSection(mem, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
        try
        {
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) return;
            IntPtr old = SelectObject(mem, dib);
            bool drawn = PrintWindow(window, mem, 2 /* PW_RENDERFULLCONTENT */);
            SelectObject(mem, old);
            unsafe { if (drawn) use(new ReadOnlySpan<uint>((void*)bits, w * h), w); }
        }
        finally
        {
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // Draws these windows over `p` (a picture of `monitor`), back to front.
    public static void DrawWindows(Pixels p, IReadOnlyList<AppWindow> windows, RECT monitor)
    {
        if (windows.Count == 0) return;
        int mw = monitor.Width;
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
        foreach (var w in windows)
        {
            if (IsHungAppWindow(w.Handle) || !GetWindowRect(w.Handle, out var wr) || wr.Width <= 0 || wr.Height <= 0) continue;
            var bi = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = wr.Width, Height = -wr.Height, Planes = 1, BitCount = 32 };
            IntPtr dib = CreateDIBSection(mem, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) continue;
            IntPtr old = SelectObject(mem, dib);
            if (PrintWindow(w.Handle, mem, 2 /* PW_RENDERFULLCONTENT */))
            {
                // Only the visible frame: the window's rectangle has invisible borders for resizing.
                var f = w.Frame;
                int l = Math.Max(f.Left, monitor.Left), t = Math.Max(f.Top, monitor.Top);
                int r = Math.Min(f.Right, monitor.Right), b = Math.Min(f.Bottom, monitor.Bottom);
                unsafe
                {
                    uint* src = (uint*)bits, dst = (uint*)p.Data;
                    long lit = 0, seen = 0;
                    for (int y = t; y < b; y += 16)
                        for (int x = l; x < r; x += 16, seen++)
                            if ((src[(long)(y - wr.Top) * wr.Width + (x - wr.Left)] & 0xFFFFFF) > 0x0A0A0A) lit++;
                    if (seen > 0 && lit * 50 > seen)
                    {
                        // Its shadow on what is under it first, as the desktop shows it.
                        if (DesktopShadows.Casts(w.Handle, f)) DesktopShadows.DrawInto(p, monitor, f, Math.Max(96, GetDpiForWindow(w.Handle)) / 96.0);
                        for (int y = t; y < b; y++)
                        {
                            uint* from = src + (long)(y - wr.Top) * wr.Width + (l - wr.Left), to = dst + (long)(y - monitor.Top) * mw + (l - monitor.Left);
                            for (int x = 0; x < r - l; x++) to[x] = from[x] | 0xFF000000;
                        }
                    }
                }
            }
            SelectObject(mem, old);
            DeleteObject(dib);
        }
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
    }

    // Windows that stay live over Lanes' animations, such as a status pill shown on every
    // desktop. Right before a picture of the screen, Lanes sends the registered message
    // "Lanes.ScreenPicture" with wParam 1 to each visible topmost window. A window that wants to
    // stay over the animation leaves itself out of screen pictures before it returns
    // (SetWindowDisplayAffinity with WDA_EXCLUDEFROMCAPTURE); Lanes then keeps it above the
    // overlay until the gesture ends. After the picture, wParam 0 tells it that it may show in
    // pictures again, so screenshots and screen sharing keep it.
    public static readonly int ScreenPictureMessage = RegisterWindowMessage("Lanes.ScreenPicture");

    // A picture of `area` without the windows that asked to stay live; `keepUnder` is the lowest
    // of those, for the overlay to go just under.
    public static Pixels ScreenWithout(RECT area, IntPtr own, out IntPtr keepUnder)
    {
        var asked = new List<IntPtr>();
        IntPtr lowest = IntPtr.Zero;
        bool pastTopmost = false;
        EnumWindows((h, _) =>
        {
            if (h == own || !IsWindowVisible(h) || Cloaked(h)) return true;
            // Lanes' own windows (its pill after a switch) are never in the picture anyway.
            if (GetWindowThreadProcessId(h, out uint pid) != 0 && pid == Environment.ProcessId) return true;
            if ((GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) == 0) { pastTopmost = true; return true; }
            // A window marked topmost that its program has put under ordinary windows (Ciao's
            // overlay after Ciao restarts) is not kept: the overlay would go under them with it.
            if (pastTopmost) return true;
            // Built-in Windows shell topmost windows never handle Lanes.ScreenPicture; skipping them
            // avoids synchronous cross-process SendMessageTimeout stalls on every capture.
            if (IsBuiltInTopmostClass(h)) return true;
            var f = Frame(h);
            if (f.Right <= area.Left || f.Left >= area.Right || f.Bottom <= area.Top || f.Top >= area.Bottom) return true;
            SendMessageTimeout(h, ScreenPictureMessage, (IntPtr)1, IntPtr.Zero, 0x2 /* SMTO_ABORTIFHUNG */, 15, out _);
            asked.Add(h);
            // Front to back, so the last one found is the lowest.
            if (GetWindowDisplayAffinity(h, out uint a) && a == WDA_EXCLUDEFROMCAPTURE) lowest = h;
            return true;
        }, IntPtr.Zero);
        if (lowest != IntPtr.Zero) DwmFlush();
        var p = Screen(area);
        foreach (var h in asked) PostMessage(h, ScreenPictureMessage, IntPtr.Zero, IntPtr.Zero);
        keepUnder = lowest;
        return p;
    }

    public static Pixels FromBitmap(Bitmap bmp)
    {
        var p = new Pixels(bmp.Width, bmp.Height);
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        unsafe
        {
            for (int y = 0; y < bmp.Height; y++)
                Buffer.MemoryCopy((void*)(data.Scan0 + y * data.Stride), (void*)(p.Data + y * bmp.Width * 4), bmp.Width * 4, bmp.Width * 4);
        }
        bmp.UnlockBits(data);
        return p;
    }

    // The desktop's wallpaper as Windows draws it on a monitor of this size (Fill, Fit, Stretch,
    // Centre or Tile), or a dark plain colour when there is none.
    // The picture file Windows shows on this desktop: its own, else the one for all desktops.
    public static string? WallpaperPath(Guid desktop)
    {
        string? path = OwnWallpaperPath(desktop) ?? Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", null) as string;
        return string.IsNullOrEmpty(path) || !File.Exists(path) ? null : path;
    }

    public static string? OwnWallpaperPath(Guid desktop)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops\Desktops\{{{desktop.ToString().ToUpperInvariant()}}}");
            return key?.GetValue("Wallpaper") is string path && File.Exists(path) ? path : null;
        }
        catch { return null; }
    }

    public static Bitmap Wallpaper(string? path, int width, int height)
    {
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(BackgroundColour());
        if (path == null) return bmp;
        string style = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallpaperStyle", "10") as string ?? "10";
        string tile = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "TileWallpaper", "0") as string ?? "0";
        try
        {
            using var img = Image.FromFile(path);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            double sx = (double)width / img.Width, sy = (double)height / img.Height;
            if (tile == "1")
            {
                using var brush = new TextureBrush(img);
                g.FillRectangle(brush, 0, 0, width, height);
            }
            else
            {
                double s = style switch { "6" => Math.Min(sx, sy), "2" => double.NaN, "0" => 1, _ => Math.Max(sx, sy) };
                if (double.IsNaN(s)) g.DrawImage(img, 0, 0, width, height);
                else
                {
                    float w = (float)(img.Width * s), h = (float)(img.Height * s);
                    g.DrawImage(img, (width - w) / 2, (height - h) / 2, w, h);
                }
            }
        }
        catch (Exception e) { Log.Write($"wallpaper {path}: {e.Message}"); }
        return bmp;
    }

    static Color BackgroundColour()
    {
        try
        {
            var parts = (Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Colors", "Background", "0 0 0") as string ?? "0 0 0").Split(' ');
            return Color.FromArgb(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
        }
        catch { return Color.Black; }
    }

    // A small, heavily blurred copy; drawn stretched it reads as a frosted background.
    public static Pixels Blurred(Bitmap src, int factor = 12)
    {
        int w = Math.Max(1, src.Width / factor), h = Math.Max(1, src.Height / factor);
        using var small = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, w, h);
        }
        var p = FromBitmap(small);
        unsafe
        {
            var px = (uint*)p.Data;
            var tmp = new uint[w * h];
            for (int pass = 0; pass < 3; pass++)
            {
                BoxBlur(px, tmp, w, h, 2, true);
                BoxBlur(px, tmp, w, h, 2, false);
            }
        }
        return p;
    }

    static unsafe void BoxBlur(uint* px, uint[] tmp, int w, int h, int r, bool horizontal)
    {
        int len = horizontal ? w : h, lines = horizontal ? h : w;
        for (int line = 0; line < lines; line++)
        {
            for (int i = 0; i < len; i++)
            {
                int b = 0, gr = 0, rd = 0, n = 0;
                for (int k = -r; k <= r; k++)
                {
                    int j = Math.Clamp(i + k, 0, len - 1);
                    uint c = horizontal ? px[line * w + j] : px[j * w + line];
                    b += (int)(c & 0xFF); gr += (int)((c >> 8) & 0xFF); rd += (int)((c >> 16) & 0xFF); n++;
                }
                tmp[horizontal ? line * w + i : i * w + line] = 0xFF000000u | (uint)(rd / n) << 16 | (uint)(gr / n) << 8 | (uint)(b / n);
            }
        }
        for (int i = 0; i < w * h; i++) px[i] = tmp[i];
    }
}
