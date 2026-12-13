using System.Numerics;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DAlpha = Vortice.DCommon.AlphaMode;
using D2DPixelFormat = Vortice.DCommon.PixelFormat;

namespace Lanes;

// Direct2D on a flip-model swap chain: every frame is drawn on the GPU and shown at the next
// vertical blank, with at most one frame queued so the picture is never behind the fingers.
sealed class Gfx : IDisposable
{
    const int D2DERR_RECREATE_TARGET = unchecked((int)0x8899000C);
    const int DXGI_ERROR_DEVICE_REMOVED = unchecked((int)0x887A0005);
    const int DXGI_ERROR_DEVICE_HUNG = unchecked((int)0x887A0006);
    const int DXGI_ERROR_DEVICE_RESET = unchecked((int)0x887A0007);
    const int DXGI_ERROR_DRIVER_INTERNAL_ERROR = unchecked((int)0x887A0020);

    public readonly ID3D11Device Device;
    readonly ID3D11DeviceContext _context;
    readonly IDXGIDevice3? _dxgi3;
    readonly IDXGIFactory2 _factory;
    readonly ID2D1Factory1 _d2dFactory;
    readonly ID2D1Device _d2dDevice;
    public readonly ID2D1DeviceContext Dc;
    public readonly IDWriteFactory Write;
    readonly ID2D1SolidColorBrush _brush;
    IDXGISwapChain1? _swap;
    IntPtr _waitable;
    ID2D1Bitmap1? _target;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public readonly bool Software;
    bool _dirty, _disposed;
    readonly Dictionary<(float, FontWeight, bool, string?), IDWriteTextFormat> _formats = new();
    readonly Dictionary<(string, IDWriteTextFormat), float> _widths = new();

    public Gfx()
    {
        Vortice.Direct3D.FeatureLevel[] levels = { Vortice.Direct3D.FeatureLevel.Level_11_1, Vortice.Direct3D.FeatureLevel.Level_11_0, Vortice.Direct3D.FeatureLevel.Level_10_1, Vortice.Direct3D.FeatureLevel.Level_10_0 };
        ID3D11Device? device = TryCreateHardwareDevice(levels);
        if (device == null)
        {
            if (D3D11.D3D11CreateDevice((IDXGIAdapter?)null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels, out device).Failure || device == null)
            {
                D3D11.D3D11CreateDevice((IDXGIAdapter?)null, DriverType.Warp, DeviceCreationFlags.BgraSupport, levels, out device).CheckError();
                Software = true;
            }
        }
        Device = device!;
        _context = Device.ImmediateContext;
        using var dxgiDevice = Device.QueryInterface<IDXGIDevice1>();
        dxgiDevice.MaximumFrameLatency = 1;
        _dxgi3 = Device.QueryInterfaceOrNull<IDXGIDevice3>();
        using var adapter = dxgiDevice.GetAdapter();
        var desc = adapter.Description;
        if (!Software && desc.Description.Contains("Basic Render Driver", StringComparison.OrdinalIgnoreCase)) Software = true;
        _factory = adapter.GetParent<IDXGIFactory2>();
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>();
        _d2dDevice = _d2dFactory.CreateDevice(dxgiDevice);
        Dc = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        Dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        Write = DWrite.DWriteCreateFactory<IDWriteFactory>();
        _brush = Dc.CreateSolidColorBrush(new Color4(1, 1, 1, 1));
        Log.Write($"graphics: {desc.Description}{(Software ? " (software)" : "")}");
    }

    // Picks a real hardware GPU (preferring one with an active monitor output and skipping
    // Microsoft Basic Render Driver / virtual software adapters so Direct2D stays on the GPU).
    static ID3D11Device? TryCreateHardwareDevice(Vortice.Direct3D.FeatureLevel[] levels)
    {
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            var candidates = new List<(IDXGIAdapter1 Adapter, bool HasOutput, ulong Vram)>();
            for (uint i = 0; factory.EnumAdapters1(i, out var adapter).Success; i++)
            {
                var d = adapter.Description1;
                bool sw = (d.Flags & AdapterFlags.Software) != 0
                    || d.VendorId == 0x1414
                    || d.Description.Contains("Basic Render Driver", StringComparison.OrdinalIgnoreCase);
                if (sw) { adapter.Dispose(); continue; }
                bool hasOutput = false;
                if (adapter.EnumOutputs(0, out var output).Success) { hasOutput = true; output.Dispose(); }
                candidates.Add((adapter, hasOutput, (ulong)d.DedicatedVideoMemory));
            }
            candidates.Sort((a, b) =>
            {
                int o = b.HasOutput.CompareTo(a.HasOutput);
                return o != 0 ? o : b.Vram.CompareTo(a.Vram);
            });
            ID3D11Device? created = null;
            foreach (var c in candidates)
            {
                if (created == null && D3D11.D3D11CreateDevice(c.Adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, levels, out var dev).Success && dev != null)
                    created = dev;
                c.Adapter.Dispose();
            }
            return created;
        }
        catch { return null; }
    }

    public static bool IsDeviceLost(Exception e) =>
        e is SharpGenException se && se.ResultCode.Code is D2DERR_RECREATE_TARGET or DXGI_ERROR_DEVICE_REMOVED or DXGI_ERROR_DEVICE_HUNG or DXGI_ERROR_DEVICE_RESET or DXGI_ERROR_DRIVER_INTERNAL_ERROR;

    public bool DeviceLost => _disposed || Device.DeviceRemovedReason.Failure;

    public void Attach(IntPtr hwnd, int width, int height)
    {
        if (_swap != null && width == Width && height == Height) return;
        Dc.Target = null;
        _target?.Dispose();
        _target = null;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        if (_swap == null)
        {
            var desc = new SwapChainDescription1
            {
                Width = (uint)Width,
                Height = (uint)Height,
                Format = Format.B8G8R8A8_UNorm,
                BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput,
                SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = Vortice.DXGI.AlphaMode.Ignore,
                Scaling = Scaling.Stretch,
                Flags = SwapChainFlags.FrameLatencyWaitableObject,
            };
            _swap = _factory.CreateSwapChainForHwnd(Device, hwnd, desc, null, null);
            _factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAll);
            using var swap2 = _swap.QueryInterface<IDXGISwapChain2>();
            swap2.MaximumFrameLatency = 1;
            _waitable = swap2.FrameLatencyWaitableObject;
        }
        else _swap.ResizeBuffers(2, (uint)Width, (uint)Height, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
        using var surface = _swap.GetBuffer<IDXGISurface>(0);
        _target = Dc.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
            new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied), 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        Dc.Target = _target;
    }

    // Waits until the swap chain can take a frame, so input read after this is as fresh as possible.
    public void WaitForFrame()
    {
        if (_waitable != IntPtr.Zero) WaitForSingleObjectEx(_waitable, 100, true);
    }

    public void Begin(Color4 clear)
    {
        Thumbnail.Hold();
        Dc.BeginDraw();
        Dc.Transform = Matrix3x2.Identity;
        Dc.Clear(clear);
    }

    // The frame goes to the screen, then the live window pictures (DWM's, see Thumbnail) move:
    // DWM moves them at its first composition after being told, but shows a frame Lanes drew
    // only once it is handed over, so told while the frame was still being drawn they could run
    // a frame ahead of what Lanes draws round them (their shadows).
    public void End()
    {
        try
        {
            Dc.EndDraw().CheckError();
            _swap!.Present(1, PresentFlags.None).CheckError();
            _dirty = false;
            if (Frames.Count < 4096) Frames.Add(System.Diagnostics.Stopwatch.GetTimestamp());
        }
        finally
        {
            Thumbnail.Release();
        }
    }

    // Direct3D frees the GPU memory of a released picture only once its queue of work is handed
    // to the GPU, which showing a frame does. MarkFreed records that a GPU bitmap was disposed
    // so Flush only hits the driver when there is actually work to retire.
    public void MarkFreed() => _dirty = true;

    public void Flush()
    {
        if (!_dirty) return;
        _dirty = false;
        _context.Flush();
    }

    public void Trim()
    {
        _dirty = false;
        _context.Flush();
        try { _dxgi3?.Trim(); } catch { }
    }

    // When each frame was handed over, for the timing line in the log after each animation.
    public readonly List<long> Frames = new();

    public string FrameStats()
    {
        if (Frames.Count < 3) { Frames.Clear(); return "no frames"; }
        var ms = Frames.Zip(Frames.Skip(1), (a, b) => (b - a) * 1000.0 / System.Diagnostics.Stopwatch.Frequency).OrderBy(x => x).ToList();
        Frames.Clear();
        return $"{ms.Count + 1} frames, median {ms[ms.Count / 2]:0.0} ms, 95% under {ms[(int)(ms.Count * 0.95)]:0.0} ms, longest {ms[^1]:0.0} ms";
    }

    public ID2D1Bitmap1 Bitmap(Pixels p) =>
        Dc.CreateBitmap(new SizeI(p.Width, p.Height), p.Data, (uint)(p.Width * 4),
            new BitmapProperties1(new D2DPixelFormat(Format.B8G8R8A8_UNorm, p.Opaque ? D2DAlpha.Ignore : D2DAlpha.Premultiplied), 96, 96, BitmapOptions.None));

    // Only the part of the pixels inside `crop` (clamped to them).
    public ID2D1Bitmap1 Bitmap(Pixels p, Native.RECT crop)
    {
        int l = Math.Clamp(crop.Left, 0, p.Width - 1), t = Math.Clamp(crop.Top, 0, p.Height - 1);
        int r = Math.Clamp(crop.Right, l + 1, p.Width), b = Math.Clamp(crop.Bottom, t + 1, p.Height);
        return Dc.CreateBitmap(new SizeI(r - l, b - t), p.Data + (nint)(((long)t * p.Width + l) * 4), (uint)(p.Width * 4),
            new BitmapProperties1(new D2DPixelFormat(Format.B8G8R8A8_UNorm, p.Opaque ? D2DAlpha.Ignore : D2DAlpha.Premultiplied), 96, 96, BitmapOptions.None));
    }

    // Uploads into an existing GPU bitmap of the same size when possible, avoiding GPU texture churn.
    public ID2D1Bitmap1 UpdateOrCreate(ID2D1Bitmap1? existing, Pixels p, Native.RECT crop)
    {
        int l = Math.Clamp(crop.Left, 0, p.Width - 1), t = Math.Clamp(crop.Top, 0, p.Height - 1);
        int r = Math.Clamp(crop.Right, l + 1, p.Width), b = Math.Clamp(crop.Bottom, t + 1, p.Height);
        int w = r - l, h = b - t;
        IntPtr src = p.Data + (nint)(((long)t * p.Width + l) * 4);
        uint pitch = (uint)(p.Width * 4);
        var alpha = p.Opaque ? D2DAlpha.Ignore : D2DAlpha.Premultiplied;
        if (existing != null && existing.PixelSize.Width == w && existing.PixelSize.Height == h && existing.PixelFormat.AlphaMode == alpha)
        {
            existing.CopyFromMemory(src, pitch).CheckError();
            return existing;
        }
        if (existing != null) { existing.Dispose(); MarkFreed(); }
        return Dc.CreateBitmap(new SizeI(w, h), src, pitch,
            new BitmapProperties1(new D2DPixelFormat(Format.B8G8R8A8_UNorm, alpha), 96, 96, BitmapOptions.None));
    }

    // A smaller copy made once with high-quality filtering, so small pictures cost nothing per frame.
    // Call between frames only.
    public ID2D1Bitmap1 Scaled(ID2D1Bitmap1 src, int w, int h, float radius = 0)
    {
        var bmp = Dc.CreateBitmap(new SizeI(Math.Max(1, w), Math.Max(1, h)), IntPtr.Zero, 0,
            new BitmapProperties1(new D2DPixelFormat(Format.B8G8R8A8_UNorm, D2DAlpha.Premultiplied), 96, 96, BitmapOptions.Target));
        Dc.Target = bmp;
        try
        {
            Dc.BeginDraw();
            Dc.Clear(new Color4(0, 0, 0, 0));
            RoundImage(src, 0, 0, w, h, radius, 1);
            Dc.EndDraw().CheckError();
            return bmp;
        }
        catch
        {
            bmp.Dispose();
            MarkFreed();
            throw;
        }
        finally
        {
            Dc.Target = _target;
        }
    }

    // Single solid-color brush reused across every draw call (zero GPU brush leaks).
    public ID2D1SolidColorBrush Brush(uint argb)
    {
        _brush.Color = Color(argb);
        return _brush;
    }

    public static Color4 Color(uint argb) =>
        new(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f, ((argb >> 24) & 0xFF) / 255f);

    public IDWriteTextFormat Font(float size, FontWeight weight = FontWeight.Normal, bool centred = false, string? family = null)
    {
        if (_formats.TryGetValue((size, weight, centred, family), out var f)) return f;
        string name = Native.UiFont(family ?? (size >= 14 ? "Segoe UI Variable Display" : "Segoe UI Variable Text"));
        try { f = Write.CreateTextFormat(name, null, weight, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, size, "en-us"); }
        catch { f = Write.CreateTextFormat("Segoe UI", null, weight, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, size, "en-us"); }
        f.WordWrapping = WordWrapping.NoWrap;
        f.ParagraphAlignment = ParagraphAlignment.Center;
        // Text too long for its place ends in "…".
        using (var sign = Write.CreateEllipsisTrimmingSign(f))
            f.SetTrimming(new Trimming { Granularity = TrimmingGranularity.Character }, sign);
        if (centred) f.TextAlignment = TextAlignment.Center;
        return _formats[(size, weight, centred, family)] = f;
    }

    public float TextWidth(string text, IDWriteTextFormat format)
    {
        if (_widths.TryGetValue((text, format), out float w)) return w;
        if (_widths.Count > 512) _widths.Clear();
        using var layout = Write.CreateTextLayout(text, format, 4000, 200);
        return _widths[(text, format)] = layout.Metrics.WidthIncludingTrailingWhitespace;
    }

    // A pixel to spare: text given exactly its own width would sometimes end in "…" as it moves,
    // the box's width coming out a hair shorter at some places on the screen.
    public void Text(string text, IDWriteTextFormat format, float x, float y, float w, float h, uint argb) =>
        Dc.DrawText(text, format, new Rect(x - 0.5f, y, w + 1, h), Brush(argb), DrawTextOptions.Clip);

    public void RoundRect(float x, float y, float w, float h, float r, uint argb) =>
        Dc.FillRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(x, y, w, h), r, r), Brush(argb));

    public void RoundRectOutline(float x, float y, float w, float h, float r, uint argb, float stroke) =>
        Dc.DrawRoundedRectangle(new RoundedRectangle(new System.Drawing.RectangleF(x, y, w, h), r, r), Brush(argb), stroke);

    public void Rect(float x, float y, float w, float h, uint argb) => Dc.FillRectangle(new Vortice.RawRectF(x, y, x + w, y + h), Brush(argb));

    public void Line(float x0, float y0, float x1, float y1, uint argb, float stroke) =>
        Dc.DrawLine(new Vector2(x0, y0), new Vector2(x1, y1), Brush(argb), stroke);

    // A soft shadow made of stacked translucent rounded rectangles; cheap and good enough at UI sizes.
    public void Shadow(float x, float y, float w, float h, float r, float blur, float dy, float alpha)
    {
        const int steps = 8;
        for (int i = steps; i >= 1; i--)
        {
            float g = blur * i / steps;
            float a = alpha / steps * 1.6f * (1 - (float)(i - 1) / steps);
            uint argb = (uint)(Math.Clamp(a, 0, 1) * 255) << 24;
            RoundRect(x - g / 2, y + dy - g / 2, w + g, h + g, r + g / 2, argb);
        }
    }

    public void Image(ID2D1Bitmap1 bmp, float x, float y, float w, float h, float opacity = 1) =>
        Dc.DrawBitmap(bmp, new Vortice.RawRectF(x, y, x + w, y + h), opacity, Vortice.Direct2D1.InterpolationMode.Linear, null, null);

    public void Image(ID2D1Bitmap1 bmp, float x, float y, float w, float h, Vortice.RawRectF source, float opacity = 1) =>
        Dc.DrawBitmap(bmp, new Vortice.RawRectF(x, y, x + w, y + h), opacity, Vortice.Direct2D1.InterpolationMode.Linear, source, null);

    // A picture with rounded corners, scaled with high-quality filtering.
    public void RoundImage(ID2D1Bitmap1 bmp, float x, float y, float w, float h, float r, float opacity)
    {
        if (r < 0.5f)
        {
            Dc.DrawBitmap(bmp, new Vortice.RawRectF(x, y, x + w, y + h), opacity, Vortice.Direct2D1.InterpolationMode.HighQualityCubic, null, null);
            return;
        }
        using var mask = _d2dFactory.CreateRoundedRectangleGeometry(new RoundedRectangle(new System.Drawing.RectangleF(x, y, w, h), r, r));
        Dc.PushLayer(new LayerParameters1
        {
            ContentBounds = new Vortice.RawRectF(x, y, x + w, y + h),
            GeometricMask = mask,
            MaskAntialiasMode = AntialiasMode.PerPrimitive,
            MaskTransform = Matrix3x2.Identity,
            Opacity = opacity,
            LayerOptions = LayerOptions1.None,
        }, null!);
        Dc.DrawBitmap(bmp, new Vortice.RawRectF(x, y, x + w, y + h), 1, Vortice.Direct2D1.InterpolationMode.HighQualityCubic, null, null);
        Dc.PopLayer();
    }

    public void Clip(float x, float y, float w, float h) => Dc.PushAxisAlignedClip(new Vortice.RawRectF(x, y, x + w, y + h), AntialiasMode.Aliased);
    public void Unclip() => Dc.PopAxisAlignedClip();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _brush.Dispose();
        foreach (var f in _formats.Values) f.Dispose();
        _formats.Clear();
        _widths.Clear();
        Dc.Target = null;
        _target?.Dispose();
        _swap?.Dispose();
        if (_waitable != IntPtr.Zero) { CloseHandle(_waitable); _waitable = IntPtr.Zero; }
        Dc.Dispose();
        _d2dDevice.Dispose();
        _d2dFactory.Dispose();
        _factory.Dispose();
        _dxgi3?.Dispose();
        Write.Dispose();
        // Force deferred destruction of the flip-model swap chain before creating a replacement on the same HWND.
        try { _context.ClearState(); _context.Flush(); } catch { }
        _context.Dispose();
        Device.Dispose();
    }

    [DllImport("kernel32.dll")] static extern uint WaitForSingleObjectEx(IntPtr handle, uint ms, bool alertable);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
}

// A picture in memory: 32-bit BGRA, premultiplied (opaque here), top row first.
sealed class Pixels : IDisposable
{
    public readonly int Width, Height;
    public IntPtr Data { get; private set; }
    public readonly bool Opaque;

    public Pixels(int width, int height, bool opaque = true)
    {
        Width = width;
        Height = height;
        Opaque = opaque;
        Data = Marshal.AllocHGlobal((nint)((long)width * height * 4));
    }

    public Pixels Copy()
    {
        var p = new Pixels(Width, Height, Opaque);
        unsafe { Buffer.MemoryCopy((void*)Data, (void*)p.Data, (long)Width * Height * 4, (long)Width * Height * 4); }
        return p;
    }

    // Crops `r` out of this picture into a new smaller Pixels.
    public Pixels Crop(Native.RECT r)
    {
        int l = Math.Clamp(r.Left, 0, Math.Max(0, Width - 1)), t = Math.Clamp(r.Top, 0, Math.Max(0, Height - 1));
        int right = Math.Clamp(r.Right, l + 1, Width), b = Math.Clamp(r.Bottom, t + 1, Height);
        var p = new Pixels(right - l, b - t, Opaque);
        unsafe
        {
            for (int y = 0; y < p.Height; y++)
                Buffer.MemoryCopy((byte*)Data + ((long)(t + y) * Width + l) * 4, (byte*)p.Data + (long)y * p.Width * 4, (long)p.Width * 4, (long)p.Width * 4);
        }
        return p;
    }

    // Copies a smaller `patch` into this picture at `(dstX, dstY)`.
    public void PasteAt(Pixels patch, int dstX, int dstY)
    {
        int x0 = Math.Max(0, dstX), y0 = Math.Max(0, dstY);
        int x1 = Math.Min(Width, dstX + patch.Width), y1 = Math.Min(Height, dstY + patch.Height);
        if (x1 <= x0 || y1 <= y0) return;
        int srcX = x0 - dstX, srcY = y0 - dstY, cols = x1 - x0;
        unsafe
        {
            for (int y = 0; y < y1 - y0; y++)
                Buffer.MemoryCopy((byte*)patch.Data + ((long)(srcY + y) * patch.Width + srcX) * 4,
                    (byte*)Data + ((long)(y0 + y) * Width + x0) * 4, (long)cols * 4, (long)cols * 4);
        }
    }

    // The part `r` of a picture of the same size, copied in.
    public void Paste(Pixels from, Native.RECT r)
    {
        if (from.Width != Width || from.Height != Height) return;
        int l = Math.Max(0, r.Left), t = Math.Max(0, r.Top), right = Math.Min(Width, r.Right), b = Math.Min(Height, r.Bottom);
        if (right <= l) return;
        unsafe
        {
            for (int y = t; y < b; y++)
                Buffer.MemoryCopy((byte*)from.Data + ((long)y * Width + l) * 4, (byte*)Data + ((long)y * Width + l) * 4, (right - l) * 4, (right - l) * 4);
        }
    }

    public void Fill(Native.RECT r, uint argb)
    {
        int l = Math.Max(0, r.Left), t = Math.Max(0, r.Top), right = Math.Min(Width, r.Right), b = Math.Min(Height, r.Bottom);
        unsafe
        {
            for (int y = t; y < b; y++)
            {
                uint* row = (uint*)Data + (long)y * Width;
                for (int x = l; x < right; x++) row[x] = argb;
            }
        }
    }

    // The colour most of this rectangle has (a bar's own colour, under what is on it).
    public uint Plain(Native.RECT r)
    {
        var count = new Dictionary<uint, (int N, long B, long G, long R)>();
        int l = Math.Max(0, r.Left), t = Math.Max(0, r.Top), right = Math.Min(Width, r.Right), b = Math.Min(Height, r.Bottom);
        unsafe
        {
            for (int y = t + 1; y < b - 1; y += 3)
                for (int x = l + 1; x < right - 1; x += 3)
                {
                    uint c = ((uint*)Data)[(long)y * Width + x];
                    // Nearly equal colours count as one (a bar can have a faint texture).
                    uint key = c & 0xF8F8F8;
                    count.TryGetValue(key, out var n);
                    count[key] = (n.N + 1, n.B + (c & 0xFF), n.G + ((c >> 8) & 0xFF), n.R + ((c >> 16) & 0xFF));
                }
        }
        if (count.Count == 0) return 0xFF202020;
        var best = count.Values.MaxBy(v => v.N);
        return 0xFF000000 | (uint)(best.R / best.N) << 16 | (uint)(best.G / best.N) << 8 | (uint)(best.B / best.N);
    }

    public void Dispose()
    {
        if (Data != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(Data);
            Data = IntPtr.Zero;
        }
    }
}
