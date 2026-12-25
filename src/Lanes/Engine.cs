using System.Collections.Concurrent;
using System.Diagnostics;
using Lanes.Core;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using static Lanes.Native;

namespace Lanes;

// Everything that runs while you swipe lives on one thread: the touchpad reports arrive here,
// the gesture is recognised here, and each frame is drawn here right after the freshest report.
sealed partial class Engine : IGestureSink
{
    const int WM_COMMAND_QUEUED = WM_USER + 1, WM_DESKTOP_CHANGED = WM_USER + 2;
    const double IdleGpuTrimSeconds = 45.0;
    const long IdleSnapshotMs = 20_000;
    const long IdleWindowCheckMs = 3_000;
    const long DeskRefreshMs = 120_000;

    sealed record CompressedSnap(byte[] Jpeg, int Width, int Height, long Version);
    sealed record PillPatch(Pixels Pixels, RECT Rect, int MonW, int MonH);

    // Deduplicated per wallpaper file path (many desktops share one wallpaper).
    sealed class WallpaperAsset : IDisposable
    {
        public byte[] SharpJpeg;
        public Pixels Blurred;
        public Pixels? TaskbarStrip;
        public RECT TaskbarRect;
        public int Width, Height;

        public WallpaperAsset(byte[] sharpJpeg, Pixels blurred, Pixels? taskbarStrip, RECT taskbarRect, int w, int h)
        {
            SharpJpeg = sharpJpeg; Blurred = blurred; TaskbarStrip = taskbarStrip; TaskbarRect = taskbarRect; Width = w; Height = h;
        }

        public void Dispose()
        {
            Blurred.Dispose();
            TaskbarStrip?.Dispose();
        }
    }

    sealed record DeskAsset(byte[] Jpeg, int Width, int Height, long At);

    readonly Settings _settings;
    readonly Tuning _tuning = new();
    readonly bool _demo;
    readonly ConcurrentQueue<Action> _commands = new();
    readonly Stopwatch _clock = Stopwatch.StartNew();
    Thread? _thread;
    MessageWindow _msg = null!;
    Overlay _overlay = null!;
    MapWindow _map = null!;
    Gfx _gfx = null!;
    Touchpad _touchpad = null!;
    readonly Dictionary<IntPtr, GestureRecognizer> _recognizers = new();
    IntPtr _activeDevice;
    LaneMap _lanes = new();
    Guid _current;

    // Pictures of each desktop: small compressed JPEGs in RAM (~150 KB each instead of 8.3 MB),
    // and GPU bitmaps kept only for the current desktop and its immediate neighbors while active.
    readonly Dictionary<Guid, CompressedSnap> _snapshots = new();
    readonly Dictionary<Guid, PillPatch> _pillPatches = new();
    readonly Dictionary<Guid, ID2D1Bitmap1> _bitmaps = new();
    readonly Dictionary<Guid, ID2D1Bitmap1> _tilePictures = new();
    readonly Dictionary<Guid, string> _wallpaperKey = new();
    readonly Dictionary<string, WallpaperAsset> _wallpaperAssets = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ID2D1Bitmap1> _wallpaperSharpGpu = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ID2D1Bitmap1> _wallpaperBlurredGpu = new(StringComparer.OrdinalIgnoreCase);
    // Whether a window covered the whole screen (the taskbar hidden) when the picture was taken.
    readonly Dictionary<Guid, bool> _fullScreen = new();
    Dark _dark = null!;
    // Each unique wallpaper's desktop background (wallpaper + icons) as a compressed JPEG in RAM
    // and an on-demand GPU bitmap for the overview.
    readonly Dictionary<string, DeskAsset> _deskAssets = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ID2D1Bitmap1> _deskBitmaps = new(StringComparer.OrdinalIgnoreCase);
    Task? _deskTask;
    // GPU bitmaps superseded while a switch is drawing them; freed once the switch finishes.
    readonly List<ID2D1Bitmap1> _deferredGpu = new();
    // Parallel JPEG decodes kicked off on finger touch / Win+Ctrl so neighbors upload in ~1 ms.
    readonly Dictionary<Guid, Task<Pixels?>> _prewarm = new();
    (string Key, Task<Pixels?> Task)? _prewarmDesk;
    long _snapVersion;
    // The overlay area the pictures on the GPU are cut for.
    RECT _picturesFor;
    Task<(Pixels Pixels, IntPtr KeepUnder)>? _touchCapture;
    Guid _touchCaptureOf;
    // Fingers on each touchpad in its last report (a laptop's own pad keeps reporting none).
    readonly Dictionary<IntPtr, int> _fingersOn = new();
    bool Touching
    {
        get
        {
            foreach (var n in _fingersOn.Values) if (n > 0) return true;
            return false;
        }
    }
    readonly Dictionary<IntPtr, long> _lastReport = new();
    readonly Dictionary<Guid, string> _titles = new();
    long _lastSnapshot;
    double _lastActiveAt;
    bool _gpuTrimmed;
    long _lastGfxRecover;

    SwitchState? _switch;
    OverviewState? _overview;
    bool _ignoring; // a swipe that Lanes leaves alone until the fingers lift

    public bool Ready { get; private set; }
    // When the engine thread last went round its loop; the tray's watchdog reads it.
    public long Heartbeat;
    public IntPtr OverlayHandle => _overlay?.Handle ?? IntPtr.Zero;
    public TaskbarButtons? Buttons { get; private set; }
    WinTab? _winTab;
    AltTab? _altTab;
    public event Action<string>? Status;

    public Engine(Settings settings, bool demo)
    {
        _settings = settings;
        _demo = demo;
    }

    public void Start()
    {
        var started = new ManualResetEventSlim();
        _thread = new Thread(() => Run(started)) { IsBackground = true, Name = "engine" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        started.Wait(10000);
    }

    public void Post(Action action)
    {
        _commands.Enqueue(action);
        if (_msg != null) PostMessage(_msg.Handle, WM_COMMAND_QUEUED, IntPtr.Zero, IntPtr.Zero);
    }

    public void Stop() => Post(() => _running = false);

    bool _running = true;

    double Now => _clock.Elapsed.TotalSeconds;

    void MarkActive()
    {
        _lastActiveAt = Now;
        _gpuTrimmed = false;
    }

    void Run(ManualResetEventSlim started)
    {
        try
        {
            _msg = new MessageWindow(this);
            _overlay = new Overlay();
            _map = new MapWindow();
            _flightWindow = new FlightWindow(inScreenshots: _demo);
            _dark = new Dark();
            _overlay.PickArea();
            _picturesFor = _overlay.Area;
            _gfx = new Gfx();
            _gfx.Attach(_overlay.Handle, _overlay.Area.Width, _overlay.Area.Height);
            _overlay.MouseMove += OnMouseMove;
            _overlay.LeftDown += OnLeftDown;
            _overlay.LeftUp += OnLeftUp;
            _overlay.MiddleUp += OnMiddleUp;
            _overlay.RightUp += OnRightUp;
            _overlay.OverviewAsked += ToggleOverview;
            _touchpad = new Touchpad(OnFrame);
            _touchpad.Register(_msg.Handle);
            _awake = new Awake();
            _shadows = new DesktopShadows();
            if (Desktops.Load())
            {
                Desktops.Pin(_overlay.Handle);
                Desktops.Pin(_map.Handle);
                Desktops.Pin(_flightWindow.Handle);
                Desktops.Pin(_dark.Handle);
                ListenForMinimize();
                WindowsPill.Repair();
                VolumeWatch.Changed += () => Post(OnVolumeChanged);
                VolumeWatch.Watch();
                Desktops.Listen(_msg.Handle, WM_DESKTOP_CHANGED);
                SetUpLanes();
                Ready = true;
                Buttons = new TaskbarButtons { Clicked = b => AppClicked(b.App) };
                _altTab = new AltTab(this);
                Desktops.Pin(_altTab.Handle);
                _winTab = new WinTab(() => Post(ToggleOverview), _altTab.OnKey, KeySwitch, KeysReady);
                BrightnessKeys.Start(on => Post(() => _dark.Set(on)));
            }
            else Status?.Invoke("This Windows version is not supported");
            MarkActive();
            PrepareWallpapers();
            ComposeMissing();
        }
        catch (Exception e)
        {
            Log.Write($"engine start: {e}");
            Status?.Invoke("Lanes could not start: see the log");
        }
        finally { started.Set(); }

        while (_running)
        {
            Interlocked.Exchange(ref Heartbeat, Environment.TickCount64);
            try
            {
                if (Animating)
                {
                    if (!MessageLoop.Pump()) break;
                    // Only windows flying to or from the taskbar: the overlay's frames are not shown.
                    if (_switch == null && _overview == null) DwmFlush();
                    else _gfx?.WaitForFrame();
                    if (!MessageLoop.Pump()) break;
                    Tick();
                    if (Animating || _overlay.Shown) Render();
                    // On the CI runner, which draws in software, frames otherwise queue up ahead of
                    // the screen while DWM moves the live window pictures at once, so recordings
                    // show the two apart. Real graphics hardware keeps them in step.
                    if (_demo) DwmFlush();
                }
                else
                {
                    // Faster while Lanes' pill is fading, a volume reveal is pending, or fingers are down;
                    // deep 1000 ms sleep when completely idle to keep background CPU near 0%.
                    uint waitMs = _map.Shown || _revealAt > 0 || WindowsPill.Hidden ? 15u
                        : _overview is { Agents.Count: > 0 } ? 50u
                        : Touching || _retakeAt > 0 || _overview != null ? 200u
                        : 1000u;
                    MessageLoop.Wait(waitMs);
                    if (!MessageLoop.Pump()) break;
                    Tick();
                    Idle();
                }
            }
            catch (Exception e)
            {
                Log.Write($"engine: {e}");
                if (Gfx.IsDeviceLost(e) || _gfx == null || _gfx.DeviceLost) RecoverGfx();
                else Reset();
            }
        }
        Shutdown();
    }

    void Shutdown()
    {
        Reset();
        DiscardTouchCapture();
        DiscardPrewarm();
        if (_minimizeHook != IntPtr.Zero) { UnhookWinEvent(_minimizeHook); _minimizeHook = IntPtr.Zero; }
        _winTab?.Dispose();
        _altTab?.Dispose();
        Buttons?.Dispose();
        _awake?.Dispose();
        _shadows?.Dispose();
        _touchpad?.Dispose();
        _sprite?.Dispose();
        DisposeAllGpuBitmaps();
        foreach (var p in _pillPatches.Values) p.Pixels.Dispose();
        _pillPatches.Clear();
        lock (_wallpaperAssets)
        {
            foreach (var a in _wallpaperAssets.Values) a.Dispose();
            _wallpaperAssets.Clear();
        }
        lock (_retired)
        {
            foreach (var (p, _) in _retired) p.Dispose();
            _retired.Clear();
        }
        Capture.ReleaseScratch();
        _gfx?.Dispose();
        _overlay?.Hide();
        _overlay?.DestroyHandle();
        _map?.Dispose();
        _flightWindow?.DestroyHandle();
        _dark?.DestroyHandle();
        _msg?.DestroyHandle();
        WindowsPill.Restore();
    }

    bool Animating => _switch != null || _overview is { } o && (o.Tracking || o.Spring != null || o.Zoom != null || o.Swipe != null || o.Moving || o.Added != null || o.Scroll != null || o.Dwell != null || o.AgentsMoving) || _flights.Count > 0 || _redraw;
    Awake? _awake;
    DesktopShadows? _shadows;
    bool _redraw;

    void Tick()
    {
        long ms = Environment.TickCount64;
        foreach (var r in _recognizers.Values) r.OnTick(ms);
        // A touchpad that went quiet (lifted fingers without a last report, or disconnected)
        // no longer holds the swipe or counts as touched.
        foreach (var (device, last) in _lastReport)
            if (ms - last > GestureRecognizer.SilenceMs && _fingersOn.GetValueOrDefault(device) > 0)
            {
                _fingersOn[device] = 0;
                if (_activeDevice == device) _activeDevice = IntPtr.Zero;
            }
        double now = Now;
        if (_switch != null) StepSwitch(now);
        if (_overview != null) StepOverview(now);
        if (_flights.Count > 0) StepFlights(now);
        if (_retakeAt > 0 && now >= _retakeAt) Retake();
        if (_map.Shown && _switch == null) StepLingeringPill(now);
        // Explorer's pop-up window goes back once Windows' pill would be gone (it stays 2 to 2.5
        // seconds), or for the volume a moment after it changed (Explorer has put it in by then).
        WindowsPill.Watch();
        if (WindowsPill.Hidden && _switch == null && now - _lastSwitchAt > 3) WindowsPill.Restore();
        if (_revealAt > 0 && now >= _revealAt)
        {
            _revealAt = 0;
            WindowsPill.Reveal();
        }
    }

    // When Lanes itself changed what is on this desktop while the overview is up (a window moved
    // away or closed, a desktop closed into this one, a switch inside it), the picture it keeps
    // of the desktop is taken again a moment later, from under the overlay; otherwise a later
    // swipe would show the desktop as it was.
    double _retakeAt;

    // The volume changed while Windows' pill is kept away: its window comes back, showing the
    // volume, unless Windows has not switched yet (its pill would then come up in it).
    double _revealAt;

    void OnVolumeChanged()
    {
        if (WindowsPill.Hidden && !(_switch is { Switched: false }) && Now - _lastSwitchAt > 0.15) _revealAt = Now + 0.06;
    }

    void RetakeSoon() => _retakeAt = Now + 0.3;

    void Retake()
    {
        _retakeAt = 0;
        if (_overview == null || _switch != null) return;
        if (!_overlay.LeaveOutOfPictures(true))
        {
            _overlay.LeaveOutOfPictures(false);
            return;
        }
        var desktop = _current;
        var monitor = _overlay.Monitor;
        var own = _overlay.Handle;
        Task.Run(() =>
        {
            DwmFlush();
            return Capture.ScreenWithout(monitor, own, out _);
        }).ContinueWith(t => Post(() =>
        {
            _overlay.LeaveOutOfPictures(false);
            if (t.Status != TaskStatus.RanToCompletion) return;
            if (desktop != _current || _overview == null) { t.Result.Dispose(); return; }
            Remember(desktop, t.Result);
            if (_overview.Strip.Tiles.FirstOrDefault(x => x.Desktop == desktop) is { } tile) TilePicture(desktop, (float)tile.Rect.W, (float)tile.Rect.H);
            _redraw = true;
            Log.Write("picture of this desktop taken again");
        }));
    }

    void Render()
    {
        _redraw = false;
        if (_gfx == null) return;
        if (_switch != null) RenderSwitch();
        else if (_overview != null) RenderOverview();
    }

    // Abandon whatever was on screen after an error: the desktop stays usable.
    void Reset()
    {
        try
        {
            Thumbnail.Release();
            if (_switch is { } sw)
            {
                foreach (var (_, thumb) in sw.PreviousWindows.Concat(sw.NextWindows).Concat(sw.FromWindows)) thumb.Dispose();
                _switch = null;
            }
            CloseOverviewNow();
            _overlay?.Hide();
            _map?.Hide();
            _ignoring = false;
            FlushDeferredGpu();
            _gfx?.Frames.Clear();
        }
        catch { }
    }

    // Recreates Direct3D/Direct2D after GPU driver reset (D2DERR_RECREATE_TARGET / DEVICE_REMOVED)
    // or display reconfiguration, instead of failing every 5 seconds until restart.
    void RecoverGfx()
    {
        Reset();
        long now = Environment.TickCount64;
        if (now - _lastGfxRecover < 2000) return;
        _lastGfxRecover = now;
        Gfx? next = null;
        try
        {
            DisposeAllGpuBitmaps();
            var old = _gfx;
            _gfx = null!;
            old?.Dispose();
            _overlay.PickArea();
            _picturesFor = _overlay.Area;
            next = new Gfx();
            next.Attach(_overlay.Handle, _overlay.Area.Width, _overlay.Area.Height);
            _gfx = next;
            next = null;
            Log.Write("graphics recovered");
        }
        catch (Exception ex)
        {
            next?.Dispose();
            Log.Write($"graphics recover failed: {ex.Message}");
        }
    }

    void DisposeAllGpuBitmaps()
    {
        foreach (var b in _bitmaps.Values) b.Dispose();
        foreach (var b in _tilePictures.Values) b.Dispose();
        foreach (var b in _wallpaperSharpGpu.Values) b.Dispose();
        foreach (var b in _wallpaperBlurredGpu.Values) b.Dispose();
        foreach (var b in _deskBitmaps.Values) b.Dispose();
        foreach (var b in _deferredGpu) b.Dispose();
        _bitmaps.Clear();
        _tilePictures.Clear();
        _wallpaperSharpGpu.Clear();
        _wallpaperBlurredGpu.Clear();
        _deskBitmaps.Clear();
        _deferredGpu.Clear();
        _gfx?.MarkFreed();
    }

    bool InUseBySwitch(ID2D1Bitmap1 bmp) =>
        _switch is { } s && (s.FromPicture == bmp || s.PreviousPicture == bmp || s.NextPicture == bmp);

    void DisposeGpu(ID2D1Bitmap1 bmp)
    {
        if (InUseBySwitch(bmp)) _deferredGpu.Add(bmp);
        else { bmp.Dispose(); _gfx?.MarkFreed(); }
    }

    void FlushDeferredGpu(ID2D1Bitmap1? keep = null)
    {
        if (_deferredGpu.Count == 0) return;
        bool kept = false;
        for (int i = _deferredGpu.Count - 1; i >= 0; i--)
        {
            var b = _deferredGpu[i];
            if (keep != null && ReferenceEquals(b, keep)) { kept = true; continue; }
            b.Dispose();
            _deferredGpu.RemoveAt(i);
            _gfx?.MarkFreed();
        }
        if (!kept) _deferredGpu.Clear();
    }

    // ---------- desktops and lanes ----------

    void SetUpLanes()
    {
        var saved = Settings.LoadLanes();
        _current = Desktops.Current;
        _lanes = saved ?? LaneMap.Fresh(Desktops.All(), _current);
        if (saved != null) _lanes.Reconcile(Desktops.All(), _current);
        else
        {
            // First start: everything you had becomes the Main lane, with a new desktop above and below.
            foreach (int lane in _lanes.EmptyLanes().ToList())
            {
                var made = Desktops.Create();
                if (made != Guid.Empty) { _lanes.Add(made, lane); _lanes.Made.Add(made); }
            }
            SyncOrder();
            _lanes.Reconcile(Desktops.All(), Desktops.Current);
            Log.Write("first start: lanes made");
        }
        Settings.SaveLanes(_lanes);
        Log.Write("lanes: " + string.Join(" | ", _lanes.Lanes.Select(l => l.Desktops.Count)) + " desktops");
    }

    // Keeps Windows' own order of desktops (Task View, Ctrl+Win+arrows) the same as the lanes read left to right, top to bottom.
    void SyncOrder()
    {
        int i = 0;
        foreach (var lane in _lanes.Lanes)
            foreach (var d in lane.Desktops)
                Desktops.Move(d, i++);
    }

    void OnDesktopChanged()
    {
        // Lanes' own switches are still going: it knows where it is going already.
        if (!Ready || !_switching.IsCompleted) return;
        var now = Desktops.Current;
        // Lanes' own switches set _current first; any other (a taskbar button, Ctrl+Win+arrow)
        // leaves the open overview showing another desktop's windows: it closes.
        if (now != _current && _overview != null && _switch == null) CloseOverviewNow();
        // A window on another desktop that comes to the front takes Windows there, even right
        // after a swipe away from it: the log says which.
        if (now != _current)
        {
            var front = GetForegroundWindow();
            Log.Write($"Windows switched to desktop {Desktops.IndexOf(now) + 1} itself, {Now - _lastSwitchAt:0.0} s after the last switch; in front: {(front == IntPtr.Zero ? "nothing" : $"{AppWindows.AppName(front)} ({ClassName(front)})")}");
        }
        _current = now;
        _lastSwitchAt = Now;
        MarkActive();
        _lanes.Reconcile(Desktops.All(), _current);
        Settings.SaveLanes(_lanes);
        // A fresh picture in a moment, once the desktop has drawn and Windows' "Desktop N" pill is gone.
        _lastSnapshot = Environment.TickCount64 - (IdleSnapshotMs - 2500);
        PrepareWallpapers();
    }

    // Desktops' names for the pill, the overview and the log, worked out once per swipe: the name
    // you gave a desktop, else "Desktop N", as Windows itself shows it.
    void RefreshTitles()
    {
        _titles.Clear();
        var all = Desktops.All();
        for (int i = 0; i < all.Count; i++)
        {
            string name = Desktops.Name(all[i]);
            _titles[all[i]] = name.Length > 0 ? name : $"Desktop {i + 1}";
        }
    }

    string Title(Guid desktop) => _titles.TryGetValue(desktop, out var t) ? t : $"Desktop {Desktops.IndexOf(desktop) + 1}";

    // ---------- pictures ----------

    void Idle(bool forceSnapshot = false)
    {
        if (!Ready || _overlay.Shown || _switch != null || _overview != null || Touching) return;
        FlushDeferredGpu();
        DiscardPrewarm();
        if (_gfx == null || _gfx.DeviceLost) { RecoverGfx(); return; }
        // Pictures let go since the last frame are freed only when dirty.
        _gfx.Flush();
        long now = Environment.TickCount64;
        bool userIdle = !forceSnapshot && !_demo && IdleInputMs() > IdleSnapshotMs;
        if (now - _lastWindowCheck >= IdleWindowCheckMs)
        {
            _lastWindowCheck = now;
            if (!userIdle) CheckOtherDesktops();
            ForgetClosed();
            CloseEmptiedFullScreen();
            LookAtTheme();
            EvictDistantGpu();
        }
        bool idleExpired = !forceSnapshot && !_demo && Now - _lastActiveAt >= IdleGpuTrimSeconds;
        if (idleExpired && !_gpuTrimmed) TrimIdleGpu();
        if (!forceSnapshot && (now - _lastSnapshot < IdleSnapshotMs || userIdle)) return;
        _lastSnapshot = now;
        _awake?.Renew();
        // As at touch time, windows that leave themselves out of Lanes' pictures (Ciao) do.
        Pixels snap;
        try { snap = Capture.ScreenWithout(PointerMonitor().Monitor, _overlay.Handle, out _); }
        finally { if (idleExpired) Capture.ReleaseScratch(); }
        Remember(_current, snap, uploadGpu: !idleExpired);
        if (!idleExpired) Warm();
        TakeDesk();
    }

    // Evicts GPU bitmaps for desktops that are no longer current or an immediate neighbor.
    void EvictDistantGpu()
    {
        var drop = PictureRetention.GpuToEvict(_bitmaps.Keys, _lanes, _current, idleExpired: false);
        foreach (var d in drop)
            if (_bitmaps.Remove(d, out var bmp)) DisposeGpu(bmp);
    }

    // After 45 s with no swipes or overview, drops full-screen GPU bitmaps and scratch DIBs
    // (keeping tiny compressed JPEGs in RAM) so idle memory stays minimal.
    void TrimIdleGpu()
    {
        _gpuTrimmed = true;
        foreach (var b in _bitmaps.Values) b.Dispose();
        foreach (var b in _deskBitmaps.Values) b.Dispose();
        foreach (var b in _wallpaperSharpGpu.Values) b.Dispose();
        _bitmaps.Clear();
        _deskBitmaps.Clear();
        _wallpaperSharpGpu.Clear();
        Capture.ReleaseScratch();
        _gfx.Trim();
    }

    readonly List<(Pixels Pixels, long At)> _retired = new();

    void Retire(Pixels p)
    {
        lock (_retired) _retired.Add((p, Environment.TickCount64));
    }

    // A full-screen window that closed leaves the desktop made for it empty: that desktop goes,
    // and from there Windows goes back to the one the window came from.
    void CloseEmptiedFullScreen()
    {
        if (_overview != null || _switch != null || _overlay.Shown) return;
        foreach (var (window, home, desk) in AppWindows.FullScreenGone())
        {
            AppWindows.Forget(window);
            var all = Desktops.All();
            if (desk == Guid.Empty || all.Count <= 1 || !all.Contains(desk)) continue;
            var monitor = PointerMonitor().Monitor;
            bool here = desk == Desktops.Current;
            var left = here ? AppWindows.OnScreen(monitor, _overlay.Handle) : AppWindows.OnOtherDesktops(monitor, _overlay.Handle).GetValueOrDefault(desk);
            if (left is { Count: > 0 }) continue;
            Guid? to = all.Contains(home) ? home : _lanes.Neighbor(desk, Direction.Left) ?? _lanes.Neighbor(desk, Direction.Right)
                ?? _lanes.Neighbor(desk, Direction.Up) ?? _lanes.Neighbor(desk, Direction.Down);
            if (to is not Guid back) continue;
            if (here) { WindowsPill.Hide(); _lastSwitchAt = Now; }
            Desktops.Remove(desk, back);
            Log.Write("a full-screen window closed: its desktop went");
            if (here)
            {
                _current = Desktops.Current is var now && now != desk ? now : back;
                _overlay.Place();
            }
            LanesChanged();
            RetakeSoon();
        }
    }

    void ForgetClosed()
    {
        var all = Desktops.All().ToHashSet();
        // Windows did not answer (Explorer restarting): nothing is known to be closed.
        if (all.Count == 0) return;
        foreach (var d in _snapshots.Keys.Concat(_wallpaperKey.Keys).Concat(_bitmaps.Keys)
            .Concat(_tilePictures.Keys).Concat(_pillPatches.Keys).Where(d => !all.Contains(d)).Distinct().ToList())
        {
            _snapshots.Remove(d);
            _wallpaperKey.Remove(d);
            if (_pillPatches.Remove(d, out var patch)) patch.Pixels.Dispose();
            if (_bitmaps.Remove(d, out var bmp)) DisposeGpu(bmp);
            if (_tilePictures.Remove(d, out var tile)) { tile.Dispose(); _gfx.MarkFreed(); }
            if (_prewarm.Remove(d, out var pt)) DisposePixelsTask(pt);
            _windowsSeen.Remove(d);
            _fullScreen.Remove(d);
            Log.Write("pictures of a closed desktop let go");
        }
        PruneUnusedWallpaperAssets();
        lock (_retired)
            for (int i = _retired.Count - 1; i >= 0; i--)
                if (Environment.TickCount64 - _retired[i].At > 10000)
                {
                    _retired[i].Pixels.Dispose();
                    _retired.RemoveAt(i);
                }
    }

    void PruneUnusedWallpaperAssets()
    {
        var referenced = _wallpaperKey.Values;
        List<string> unusedAssets;
        lock (_wallpaperAssets) unusedAssets = PictureRetention.UnusedKeys(_wallpaperAssets.Keys, referenced);
        foreach (var key in unusedAssets)
        {
            lock (_wallpaperAssets)
                if (_wallpaperAssets.Remove(key, out var asset))
                {
                    Retire(asset.Blurred);
                    if (asset.TaskbarStrip != null) Retire(asset.TaskbarStrip);
                }
            if (_wallpaperSharpGpu.Remove(key, out var sg)) DisposeGpu(sg);
            if (_wallpaperBlurredGpu.Remove(key, out var bg)) { bg.Dispose(); _gfx.MarkFreed(); }
            _deskAssets.Remove(key);
            if (_deskBitmaps.Remove(key, out var db)) { db.Dispose(); _gfx.MarkFreed(); }
        }
    }

    string KeyFor(Guid desktop)
    {
        if (_wallpaperKey.TryGetValue(desktop, out var key)) return key;
        return _wallpaperKey[desktop] = Capture.WallpaperPath(desktop) ?? "";
    }

    // The desktop under the windows (wallpaper and icons), deduplicated by wallpaper path,
    // stored compressed (~150 KB) in RAM and uploaded to GPU only when needed by the overview.
    void TakeDesk()
    {
        if (_deskTask is { IsCompleted: false }) return;
        string key = KeyFor(_current);
        if (_deskAssets.TryGetValue(key, out var had) && Environment.TickCount64 - had.At < DeskRefreshMs) return;
        var desktop = _current;
        var monitor = PointerMonitor().Monitor;
        _deskTask = Task.Run(() =>
        {
            using var p = Capture.Desktop(monitor);
            if (p == null) return (DeskAsset?)null;
            return new DeskAsset(Capture.EncodeJpeg(p), p.Width, p.Height, Environment.TickCount64);
        }).ContinueWith(t => Post(() =>
        {
            if (t.Status != TaskStatus.RanToCompletion || t.Result is not { } asset) return;
            // Taken while Windows was switching: it may show the other desktop's wallpaper.
            if (desktop != _current || Now - _lastSwitchAt < 1) return;
            _deskAssets[key] = asset;
            if (_deskBitmaps.Remove(key, out var b)) { b.Dispose(); _gfx.MarkFreed(); }
        }));
    }

    ID2D1Bitmap1? DeskPicture(Guid desktop)
    {
        string key = KeyFor(desktop);
        if (_deskBitmaps.TryGetValue(key, out var b)) return b;
        Pixels? decoded = TakePrewarmDesk(key);
        if (decoded == null && _deskAssets.TryGetValue(key, out var d)
            && d.Width == _overlay.Monitor.Width && d.Height == _overlay.Monitor.Height)
            decoded = Capture.DecodeJpeg(d.Jpeg);
        if (decoded != null)
        {
            try
            {
                if (decoded.Width == _overlay.Monitor.Width && decoded.Height == _overlay.Monitor.Height)
                    return _deskBitmaps[key] = _gfx.Bitmap(decoded, Inner);
            }
            finally { decoded.Dispose(); }
        }
        return WallpaperSharp(desktop);
    }

    // ---------- windows moved to other desktops ----------

    // The windows on each other desktop when Lanes last looked. One moved there since (or one
    // that left or closed) would otherwise be missing from its picture, and come in late, after
    // the swipe: the picture gets the new window drawn in, or is made again from the windows.
    readonly Dictionary<Guid, List<AppWindow>> _windowsSeen = new();
    readonly HashSet<Guid> _redrawing = new();
    long _lastWindowCheck;

    void CheckOtherDesktops()
    {
        var monitor = PointerMonitor().Monitor;
        var all = AppWindows.OnOtherDesktops(monitor, _overlay.Handle);
        // This desktop's picture is taken live; it is looked at again once you have left it.
        _windowsSeen.Remove(_current);
        foreach (var d in Desktops.All())
        {
            if (d == _current || _redrawing.Contains(d)) continue;
            var now = all.GetValueOrDefault(d) ?? new List<AppWindow>();
            if (!_windowsSeen.TryGetValue(d, out var seen))
            {
                _windowsSeen[d] = now;
                continue;
            }
            static bool Same(AppWindow a, AppWindow b) => a.Handle == b.Handle && a.Frame.Left == b.Frame.Left && a.Frame.Top == b.Frame.Top
                && a.Frame.Right == b.Frame.Right && a.Frame.Bottom == b.Frame.Bottom;
            if (seen.Count == now.Count && seen.Zip(now).All(x => Same(x.First, x.Second))) continue;
            _windowsSeen[d] = now;
            var came = now.Where(w => !seen.Any(x => Same(x, w))).ToList();
            bool onlyCame = seen.All(x => now.Any(w => Same(x, w)));
            Redraw(d, onlyCame ? came : null, now, monitor);
        }
    }

    // A new picture of desktop `d` on the thread pool: the one it has with the windows that came
    // drawn over it, or (`came` null) its wallpaper with all its windows.
    void Redraw(Guid d, List<AppWindow>? came, List<AppWindow> windows, RECT monitor)
    {
        _snapshots.TryGetValue(d, out var had);
        byte[]? baseJpeg = came != null && had != null && had.Width == monitor.Width && had.Height == monitor.Height ? had.Jpeg : null;
        string key = KeyFor(d);
        var front = windows.Count > 0 ? windows[^1] : null;
        bool full = front != null && front.Frame.Left <= monitor.Left && front.Frame.Top <= monitor.Top
            && front.Frame.Right >= monitor.Right && front.Frame.Bottom >= monitor.Bottom;
        _redrawing.Add(d);
        Task.Run(() =>
        {
            Pixels? picture = baseJpeg != null ? Capture.DecodeJpeg(baseJpeg) : null;
            if (picture != null) Capture.DrawWindows(picture, came!, monitor);
            else
            {
                using var wall = WallpaperPixels(d, key, monitor);
                picture = Capture.Composed(wall, windows, monitor);
            }
            using (picture) return (Jpeg: Capture.EncodeJpeg(picture), picture.Width, picture.Height);
        }).ContinueWith(t => Post(() =>
        {
            _redrawing.Remove(d);
            if (t.Status != TaskStatus.RanToCompletion) return;
            // You went there meanwhile: the picture taken then is newer.
            if (d == _current || _snapshots.GetValueOrDefault(d) != had) return;
            var (jpeg, w, h) = t.Result;
            _snapshots[d] = new CompressedSnap(jpeg, w, h, ++_snapVersion);
            if (_bitmaps.Remove(d, out var bmp)) DisposeGpu(bmp);
            if (_tilePictures.Remove(d, out var tile)) { tile.Dispose(); _gfx.MarkFreed(); }
            if (_prewarm.Remove(d, out var pt)) DisposePixelsTask(pt);
            _fullScreen[d] = full;
            Repicture(d);
            Log.Write($"picture of desktop {Desktops.IndexOf(d) + 1} {(baseJpeg != null ? $"took in {string.Join(", ", came!.Select(w => w.App))}" : "made again from its windows")}");
        }));
    }

    // A desktop's picture changed while the overview is open: its tile shows the new one.
    void Repicture(Guid d)
    {
        if (_overview?.Strip.Tiles.FirstOrDefault(x => x.Kind == TileKind.Desktop && x.Desktop == d) is { } tile)
        {
            TilePicture(d, (float)tile.Rect.W, (float)tile.Rect.H);
            _redraw = true;
        }
    }

    // Caller must Dispose the returned Pixels (decoded on demand so wallpapers don't sit as 8.3 MB in RAM).
    Pixels WallpaperPixels(Guid d, string key, RECT monitor)
    {
        var asset = EnsureWallpaperAsset(d, key, monitor);
        return Capture.DecodeJpeg(asset.SharpJpeg) ?? MakeWallpaperPixels(key.Length > 0 ? key : null, monitor);
    }

    static Pixels MakeWallpaperPixels(string? path, RECT monitor)
    {
        using var bmp = Capture.Wallpaper(path, monitor.Width, monitor.Height);
        return Capture.FromBitmap(bmp);
    }

    // ---------- the taskbar in pictures ----------

    static readonly string[] TaskbarClasses = { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

    // Where the taskbar is in a picture of the whole monitor.
    static RECT? TaskbarOn(RECT monitor)
    {
        foreach (var cls in TaskbarClasses)
            for (IntPtr h = IntPtr.Zero; (h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero;)
            {
                if (!IsWindowVisible(h)) continue;
                var f = Frame(h);
                int l = Math.Max(f.Left, monitor.Left), t = Math.Max(f.Top, monitor.Top), r = Math.Min(f.Right, monitor.Right), b = Math.Min(f.Bottom, monitor.Bottom);
                if (r > l && b > t) return new RECT(l - monitor.Left, t - monitor.Top, r - monitor.Left, b - monitor.Top);
            }
        return null;
    }

    // Puts the pictures a swipe from here may need on the GPU ahead of time, so the first frame
    // of a swipe does not wait for uploads.
    void Warm()
    {
        Picture(_current);
        if (_lanes.Neighbor(_current, Direction.Left) is Guid l) Picture(l);
        if (_lanes.Neighbor(_current, Direction.Right) is Guid r) Picture(r);
        if (_lanes.Neighbor(_current, Direction.Up) is Guid u) Picture(u);
        if (_lanes.Neighbor(_current, Direction.Down) is Guid d) Picture(d);
    }

    // Uploads `pixels` to GPU immediately (if active), updates the tiny pill patch, and compresses
    // to JPEG asynchronously on the thread pool before disposing `pixels`.
    void Remember(Guid desktop, Pixels pixels, bool uploadGpu = true)
    {
        int w = pixels.Width, h = pixels.Height;
        long ver;
        try
        {
            var monitor = PointerMonitor().Monitor;
            CoverPill(desktop, pixels, monitor);
            SavePillPatch(desktop, pixels, monitor);

            _fullScreen[desktop] = FullScreenInFront(w, h);
            if (!_fullScreen[desktop] && monitor.Width == w && monitor.Height == h && TaskbarOn(monitor) is RECT bar)
            {
                string key = KeyFor(desktop);
                Pixels? strip = null;
                RECT stripRect = default;
                lock (_wallpaperAssets)
                    if (_wallpaperAssets.TryGetValue(key, out var wa) && wa.Width == w && wa.Height == h && wa.TaskbarStrip != null)
                    { strip = wa.TaskbarStrip; stripRect = wa.TaskbarRect; }
                if (strip != null && stripRect.Left == bar.Left && stripRect.Top == bar.Top && stripRect.Width == bar.Width && stripRect.Height == bar.Height)
                    pixels.PasteAt(strip, bar.Left, bar.Top);
                else pixels.Fill(bar, pixels.Plain(bar));
            }

            if (uploadGpu && w == _overlay.Monitor.Width && h == _overlay.Monitor.Height)
            {
                _bitmaps.TryGetValue(desktop, out var existing);
                // Update in-place if not currently held by an active switch; else replace and defer disposal.
                if (existing != null && InUseBySwitch(existing))
                {
                    DisposeGpu(existing);
                    _bitmaps[desktop] = _gfx.Bitmap(pixels, Inner);
                }
                else _bitmaps[desktop] = _gfx.UpdateOrCreate(existing, pixels, Inner);
            }
            else if (_bitmaps.Remove(desktop, out var oldBmp)) DisposeGpu(oldBmp);

            if (_tilePictures.Remove(desktop, out var tile)) { tile.Dispose(); _gfx?.MarkFreed(); }
            if (_prewarm.Remove(desktop, out var pt)) DisposePixelsTask(pt);
            ver = ++_snapVersion;
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
        Task.Run(() =>
        {
            try { return Capture.EncodeJpeg(pixels); }
            finally { pixels.Dispose(); }
        }).ContinueWith(t => Post(() =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            if (_snapshots.TryGetValue(desktop, out var cur) && cur.Version > ver) return;
            _snapshots[desktop] = new CompressedSnap(t.Result, w, h, ver);
        }));
    }

    RECT PillPatchRect(MONITORINFO mi, int width, int height)
    {
        float s = _overlay.Scale, edge = 10 * s;
        var font = _gfx.Font(14 * s, FontWeight.Normal, centred: true, family: "Segoe UI Variable Text");
        float pw = Math.Max(_gfx.TextWidth(Title(_current), font) + 69 * s, 160 * s), ph = 48 * s;
        float cx = (mi.Work.Left + mi.Work.Right) / 2f - mi.Monitor.Left, bottom = mi.Work.Bottom - mi.Monitor.Top - 13 * s;
        int l = Math.Max(0, (int)(cx - pw / 2 - edge)), r = Math.Min(width, (int)(cx + pw / 2 + edge));
        int t = Math.Max(0, (int)(bottom - ph - edge)), b = Math.Min(height, (int)(bottom + edge));
        return new RECT(l, t, r, b);
    }

    void SavePillPatch(Guid desktop, Pixels pixels, RECT monitor)
    {
        if (monitor.Width != pixels.Width || monitor.Height != pixels.Height) return;
        var mi = PointerMonitor();
        if (mi.Monitor.Width != pixels.Width || mi.Monitor.Height != pixels.Height) return;
        var r = PillPatchRect(mi, pixels.Width, pixels.Height);
        if (r.Width <= 0 || r.Height <= 0) return;
        if (_pillPatches.Remove(desktop, out var old)) old.Pixels.Dispose();
        _pillPatches[desktop] = new PillPatch(pixels.Crop(r), r, pixels.Width, pixels.Height);
    }

    // A picture taken within two seconds of a switch can have Windows' "Desktop N" pill in it
    // (after a switch with the keyboard, or when Lanes could not keep it away), and the copy
    // would ride on the desktop through the next swipe. Its place is filled from the tiny patch
    // saved from the picture this desktop had before, blended in at the edges.
    void CoverPill(Guid desktop, Pixels fresh, RECT monitor)
    {
        if (Now - _lastSwitchAt > 2.3 || monitor.Width != fresh.Width || monitor.Height != fresh.Height) return;
        if (!_pillPatches.TryGetValue(desktop, out var patch) || patch.MonW != fresh.Width || patch.MonH != fresh.Height) return;
        float edge = 10 * _overlay.Scale;
        var pr = patch.Rect;
        int l = Math.Max(0, pr.Left), t = Math.Max(0, pr.Top), r = Math.Min(fresh.Width, pr.Right), b = Math.Min(fresh.Height, pr.Bottom);
        if (r <= l || b <= t) return;
        unsafe
        {
            byte* to = (byte*)fresh.Data, from = (byte*)patch.Pixels.Data;
            int pw = patch.Pixels.Width;
            for (int y = t; y < b; y++)
                for (int x = l; x < r; x++)
                {
                    float d = Math.Min(Math.Min(x - l, r - 1 - x), Math.Min(y - t, b - 1 - y));
                    float k = Math.Clamp(d / edge, 0, 1);
                    long di = ((long)y * fresh.Width + x) * 4;
                    long si = ((long)(y - pr.Top) * pw + (x - pr.Left)) * 4;
                    for (int c = 0; c < 4; c++) to[di + c] = (byte)(to[di + c] + (from[si + c] - to[di + c]) * k);
                }
        }
    }

    // A window in front that covers the whole monitor (a video, a game, a browser in full
    // screen): Windows hides the taskbar behind it.
    bool FullScreenInFront(int width, int height)
    {
        var fg = GetForegroundWindow();
        // The taskbar is the active window while the overview shows it over a full-screen window
        // (see LiftTaskbar): then the window in front of the others tells.
        if (fg != IntPtr.Zero && _overview != null && IsTaskbarClass(fg))
            fg = AppWindows.OnScreen(_overlay.Monitor, _overlay.Handle).LastOrDefault()?.Handle ?? IntPtr.Zero;
        if (fg == IntPtr.Zero || fg == _overlay.Handle || IsShellClass(fg)) return false;
        var m = MonitorOf(MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST)).Monitor;
        if (m.Width != width || m.Height != height) return false;
        var f = Frame(fg);
        return f.Left <= m.Left && f.Top <= m.Top && f.Right >= m.Right && f.Bottom >= m.Bottom;
    }

    bool FullScreen(Guid? desktop) => desktop is Guid d && _fullScreen.GetValueOrDefault(d);

    // The overlay covers the monitor the pointer is on. Call while the overlay is hidden.
    void UseArea()
    {
        var area = _overlay.PickArea();
        if (area.Left == _picturesFor.Left && area.Top == _picturesFor.Top && area.Right == _picturesFor.Right && area.Bottom == _picturesFor.Bottom
            && _gfx.Width == area.Width && _gfx.Height == area.Height) return;
        DisposeAllGpuBitmaps();
        _picturesFor = area;
        _gfx.Attach(_overlay.Handle, area.Width, area.Height);
    }

    // The taskbar, as a live picture where it is: it stays put while desktops move under it, as
    // the real one would. Lanes covers the whole monitor so that nothing else shows in the
    // taskbar's place (a full-screen video behind the window in front). Registered after the
    // windows' pictures, so it is drawn over them; call again after new ones.
    Thumbnail? _taskbar;

    void RaiseTaskbar()
    {
        DropTaskbar();
        if (TaskbarWindow() is not IntPtr h) return;
        _taskbar = new Thumbnail(_overlay.Handle, h);
        for (int i = 0; i < Shade.Length; i++) _taskbarShade.Add(new Thumbnail(_overlay.Handle, h));
    }

    // The taskbar on the overlay's monitor.
    IntPtr? TaskbarWindow()
    {
        var m = _overlay.Monitor;
        foreach (var cls in TaskbarClasses)
            for (IntPtr h = IntPtr.Zero; (h = FindWindowEx(IntPtr.Zero, h, cls, null)) != IntPtr.Zero;)
            {
                var f = Frame(h);
                if (IsWindowVisible(h) && f.Right > m.Left && f.Left < m.Right && f.Bottom > m.Top && f.Top < m.Bottom) return h;
            }
        return null;
    }

    void DropTaskbar()
    {
        _taskbar?.Dispose();
        _taskbar = null;
        foreach (var t in _taskbarShade) t.Dispose();
        _taskbarShade.Clear();
    }

    readonly List<Thumbnail> _taskbarShade = new();
    static readonly float[] Shade = Enumerable.Range(0, 16).Select(i => 0.3f * MathF.Pow(1 - (i + 0.5f) / 16, 2)).ToArray();
    const float ShadeReach = 56, ShadeGap = 24;

    void PlaceTaskbar(float opacity, float away = 0)
    {
        if (_taskbar is not { } t) return;
        var f = Frame(t.Window);
        var m = _overlay.Monitor;
        float shift = away * f.Height * (f.Top <= m.Top && f.Bottom < m.Bottom ? -1 : 1);
        t.Place(f.Left - _overlay.Area.Left, f.Top - _overlay.Area.Top + shift, f.Width, f.Height, away >= 0.999f ? 0 : opacity);
        for (int i = 0; i < _taskbarShade.Count; i++) _taskbarShade[i].Place(0, 0, 1, 1, 0);
    }

    void PlaceTaskbar(bool horizontal, ReadOnlySpan<(float From, float To)> covers, float depth)
    {
        if (_taskbar is not { } t) return;
        var f = Frame(t.Window);
        float x = f.Left - _overlay.Area.Left, y = f.Top - _overlay.Area.Top;
        float a0 = horizontal ? x : y, a1 = a0 + (horizontal ? f.Width : f.Height);
        for (int ci = 0; ci < covers.Length; ci++)
        {
            var (c0, c1) = covers[ci];
            if (c1 <= a0 || c0 >= a1) continue;
            if (c0 <= a0) a0 = Math.Max(a0, c1);
            else if (c1 >= a1) a1 = Math.Min(a1, c0);
            else if (c0 - a0 >= a1 - c1) a1 = c0;
            else a0 = c1;
        }
        // Wholly under full-screen windows.
        if (a1 - a0 < 0.5f)
        {
            t.Place(0, 0, 1, 1, 0);
            for (int i = 0; i < _taskbarShade.Count; i++) _taskbarShade[i].Place(0, 0, 1, 1, 0);
            return;
        }
        // The nearest window edge that faces the visible part, and which way its shadow falls.
        float reach = ShadeReach * _overlay.Scale, near = ShadeGap * _overlay.Scale, edge = 0;
        int way = 0;
        for (int ci = 0; ci < covers.Length; ci++)
        {
            var (c0, c1) = covers[ci];
            if (c1 <= a0 + 0.5f && a0 - c1 < near && (way == 0 || a0 - c1 < Math.Abs(edge - (way > 0 ? a0 : a1)))) { edge = c1; way = 1; }
            else if (c0 >= a1 - 0.5f && c0 - a1 < near && (way == 0 || c0 - a1 < Math.Abs(edge - (way > 0 ? a0 : a1)))) { edge = c0; way = -1; }
        }
        if (way != 0) depth *= 1 - Math.Clamp((way > 0 ? a0 - edge : edge - a1) / near, 0, 1);
        float m0 = way > 0 ? Math.Max(a0, edge + reach) : a0, m1 = way < 0 ? Math.Min(a1, edge - reach) : a1;
        t.PlaceCut(x, y, f.Width, f.Height, m0, Math.Max(m0, m1), horizontal);
        float step = reach / _taskbarShade.Count;
        for (int i = 0; i < _taskbarShade.Count; i++)
        {
            if (way == 0) { _taskbarShade[i].Place(0, 0, 1, 1, 0); continue; }
            float s0 = way > 0 ? edge + i * step : edge - (i + 1) * step, s1 = s0 + step;
            s0 = Math.Clamp(s0, a0, a1);
            s1 = Math.Clamp(s1, a0, a1);
            if (s1 - s0 >= 0.5f)
            {
                if (horizontal) _gfx.Rect(s0, y, s1 - s0, f.Height, 0xFF000000);
                else _gfx.Rect(x, s0, f.Width, s1 - s0, 0xFF000000);
            }
            _taskbarShade[i].PlaceCut(x, y, f.Width, f.Height, s0, s1, horizontal, 1 - Shade[i] * depth);
        }
    }

    // The top of the screen below the taskbar, in the overlay's own coordinates.
    float WorkTop => _overlay.Work.Top - _overlay.Area.Top;

    // The overlay's part of the monitor, in the pixels of a picture of the whole monitor.
    RECT Inner => new(_overlay.Area.Left - _overlay.Monitor.Left, _overlay.Area.Top - _overlay.Monitor.Top,
        _overlay.Area.Right - _overlay.Monitor.Left, _overlay.Area.Bottom - _overlay.Monitor.Top);

    ID2D1Bitmap1? Picture(Guid desktop)
    {
        if (_bitmaps.TryGetValue(desktop, out var b)) return b;
        Pixels? decoded = TakePrewarm(desktop);
        if (decoded == null && _snapshots.TryGetValue(desktop, out var snap)
            && snap.Width == _overlay.Monitor.Width && snap.Height == _overlay.Monitor.Height)
            decoded = Capture.DecodeJpeg(snap.Jpeg);
        if (decoded != null)
        {
            try
            {
                if (decoded.Width == _overlay.Monitor.Width && decoded.Height == _overlay.Monitor.Height)
                    return _bitmaps[desktop] = _gfx.Bitmap(decoded, Inner);
            }
            finally { decoded.Dispose(); }
        }
        return WallpaperSharp(desktop);
    }

    ID2D1Bitmap1? TilePicture(Guid desktop, float w, float h)
    {
        if (_tilePictures.TryGetValue(desktop, out var t) && Math.Abs(t.PixelSize.Width - (int)w) <= 1) return t;
        if (t != null) { t.Dispose(); _gfx.MarkFreed(); }
        var full = Picture(desktop);
        if (full == null) return null;
        return _tilePictures[desktop] = _gfx.Scaled(full, (int)w, (int)h, 8 * _overlay.Scale);
    }

    ID2D1Bitmap1? WallpaperBlurred(Guid desktop)
    {
        string key = KeyFor(desktop);
        if (_wallpaperBlurredGpu.TryGetValue(key, out var b)) return b;
        var asset = EnsureWallpaperAsset(desktop, key, _overlay.Monitor);
        var inner = Inner;
        double k = (double)asset.Blurred.Width / Math.Max(1, asset.Width);
        var small = new RECT((int)(inner.Left * k), (int)(inner.Top * k), (int)Math.Ceiling(inner.Right * k), (int)Math.Ceiling(inner.Bottom * k));
        return _wallpaperBlurredGpu[key] = _gfx.Bitmap(asset.Blurred, small);
    }

    ID2D1Bitmap1? WallpaperSharp(Guid desktop)
    {
        string key = KeyFor(desktop);
        if (_wallpaperSharpGpu.TryGetValue(key, out var s)) return s;
        var asset = EnsureWallpaperAsset(desktop, key, _overlay.Monitor);
        using var px = Capture.DecodeJpeg(asset.SharpJpeg) ?? MakeWallpaperPixels(key.Length > 0 ? key : null, _overlay.Monitor);
        return _wallpaperSharpGpu[key] = _gfx.Bitmap(px, Inner);
    }

    WallpaperAsset EnsureWallpaperAsset(Guid desktop, string key, RECT monitor)
    {
        lock (_wallpaperAssets)
            if (_wallpaperAssets.TryGetValue(key, out var had) && had.Width == monitor.Width && had.Height == monitor.Height)
                return had;
        return MakeWallpaperAsset(key, monitor);
    }

    // Builds the deduplicated wallpaper asset (compressed sharp JPEG, tiny blurred pixels, and
    // tiny taskbar strip — ~0.6 MB total instead of 16.6 MB per desktop).
    WallpaperAsset MakeWallpaperAsset(string key, RECT monitor)
    {
        string? path = key.Length > 0 ? key : null;
        using var full = Capture.Wallpaper(path, monitor.Width, monitor.Height);
        using var sharp = Capture.FromBitmap(full);
        var blurred = Capture.Blurred(full);
        var jpeg = Capture.EncodeJpeg(sharp);
        Pixels? strip = null;
        RECT bar = default;
        if (TaskbarOn(monitor) is RECT b && b.Width > 0 && b.Height > 0)
        {
            bar = b;
            strip = sharp.Crop(b);
        }
        var asset = new WallpaperAsset(jpeg, blurred, strip, bar, monitor.Width, monitor.Height);
        lock (_wallpaperAssets)
        {
            if (_wallpaperAssets.Remove(key, out var old))
            {
                Retire(old.Blurred);
                if (old.TaskbarStrip != null) Retire(old.TaskbarStrip);
            }
            _wallpaperAssets[key] = asset;
        }
        return asset;
    }

    // Pictures of the desktops Lanes has none of (it just started), made from their windows (see
    // Capture.Composed), so the first swipe to one shows it as it is rather than its bare
    // wallpaper. A real picture replaces each once you are there.
    void ComposeMissing()
    {
        if (!Ready) return;
        var monitor = _overlay.Monitor;
        var jobs = Desktops.All().Where(d => d != _current && !_snapshots.ContainsKey(d))
            .Select(d => (Desktop: d, Key: KeyFor(d), Windows: AppWindows.OnScreen(monitor, _overlay.Handle, d))).ToList();
        if (jobs.Count == 0) return;
        Task.Run(() =>
        {
            long t0 = Environment.TickCount64;
            foreach (var (d, key, windows) in jobs)
                try
                {
                    using var wall = WallpaperPixels(d, key, monitor);
                    using var picture = Capture.Composed(wall, windows, monitor);
                    var jpeg = Capture.EncodeJpeg(picture);
                    int pw = picture.Width, ph = picture.Height;
                    var front = windows.Count > 0 ? windows[^1] : null;
                    bool full = front != null && front.Frame.Left <= monitor.Left && front.Frame.Top <= monitor.Top
                        && front.Frame.Right >= monitor.Right && front.Frame.Bottom >= monitor.Bottom;
                    Post(() =>
                    {
                        if (_snapshots.ContainsKey(d)) return;
                        _snapshots[d] = new CompressedSnap(jpeg, pw, ph, ++_snapVersion);
                        if (_bitmaps.Remove(d, out var bmp)) DisposeGpu(bmp);
                        if (_tilePictures.Remove(d, out var tile)) { tile.Dispose(); _gfx.MarkFreed(); }
                        _fullScreen[d] = full;
                        Repicture(d);
                    });
                }
                catch (Exception e) { Log.Write($"picture of desktop {Desktops.IndexOf(d) + 1}: {e.Message}"); }
            Log.Write($"pictures of {jobs.Count} desktops made from their windows in {Environment.TickCount64 - t0} ms");
        });
    }

    // Makes the wallpapers ahead of time (deduplicated by path), and again for a desktop whose
    // picture file changed.
    void PrepareWallpapers()
    {
        if (!Ready) return;
        var all = Desktops.All();
        var monitor = _overlay.Monitor;
        var prevKeys = new Dictionary<Guid, string>(_wallpaperKey);
        Task.Run(() =>
        {
            var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in all)
                try
                {
                    string key = Capture.WallpaperPath(d) ?? "";
                    bool hadKey = prevKeys.TryGetValue(d, out var oldKey);
                    bool keyChanged = hadKey && !string.Equals(oldKey, key, StringComparison.OrdinalIgnoreCase);
                    bool assetReady;
                    lock (_wallpaperAssets)
                        assetReady = _wallpaperAssets.TryGetValue(key, out var a) && a.Width == monitor.Width && a.Height == monitor.Height;
                    if (!assetReady && built.Add(key)) MakeWallpaperAsset(key, monitor);
                    if (!hadKey || keyChanged) Post(() => WallpaperChanged(d, key, keyChanged));
                }
                catch (Exception e) { Log.Write($"wallpaper: {e.Message}"); }
        });
    }

    void WallpaperChanged(Guid desktop, string key, bool changed)
    {
        _wallpaperKey[desktop] = key;
        if (!changed) return;
        Log.Write($"wallpaper of desktop {Desktops.IndexOf(desktop) + 1} changed");
        if (_wallpaperSharpGpu.Remove(key, out var sg)) DisposeGpu(sg);
        if (_wallpaperBlurredGpu.Remove(key, out var bg)) { bg.Dispose(); _gfx.MarkFreed(); }
        if (!_snapshots.ContainsKey(desktop) && _tilePictures.Remove(desktop, out var t)) { t.Dispose(); _gfx.MarkFreed(); }
        PruneUnusedWallpaperAssets();
        _redraw = true;
    }

    // ---------- pre-warm neighbor JPEG decodes on touch / Win+Ctrl ----------

    void PrewarmNeighbors()
    {
        var mon = _overlay.Monitor;
        foreach (var d in PictureRetention.HotDesktops(_lanes, _current))
        {
            if (d == _current || _bitmaps.ContainsKey(d) || _prewarm.ContainsKey(d)) continue;
            if (_snapshots.TryGetValue(d, out var snap) && snap.Width == mon.Width && snap.Height == mon.Height)
            {
                var bytes = snap.Jpeg;
                _prewarm[d] = Task.Run(() => Capture.DecodeJpeg(bytes));
            }
        }
        string dk = KeyFor(_current);
        if (!_deskBitmaps.ContainsKey(dk) && (_prewarmDesk == null || _prewarmDesk.Value.Key != dk)
            && _deskAssets.TryGetValue(dk, out var da) && da.Width == mon.Width && da.Height == mon.Height)
        {
            if (_prewarmDesk is { } old) DisposePixelsTask(old.Task);
            var bytes = da.Jpeg;
            _prewarmDesk = (dk, Task.Run(() => Capture.DecodeJpeg(bytes)));
        }
    }

    Pixels? TakePrewarm(Guid desktop)
    {
        if (!_prewarm.Remove(desktop, out var task)) return null;
        try
        {
            if (task.Wait(80)) return task.Result;
        }
        catch { }
        DisposePixelsTask(task);
        return null;
    }

    Pixels? TakePrewarmDesk(string key)
    {
        if (_prewarmDesk is not { } pd || !string.Equals(pd.Key, key, StringComparison.OrdinalIgnoreCase)) return null;
        _prewarmDesk = null;
        try
        {
            if (pd.Task.Wait(80)) return pd.Task.Result;
        }
        catch { }
        DisposePixelsTask(pd.Task);
        return null;
    }

    void DiscardPrewarm()
    {
        if (_prewarm.Count > 0)
        {
            foreach (var t in _prewarm.Values) DisposePixelsTask(t);
            _prewarm.Clear();
        }
        if (_prewarmDesk is { } pd)
        {
            _prewarmDesk = null;
            DisposePixelsTask(pd.Task);
        }
    }

    static void DisposePixelsTask(Task<Pixels?> task) =>
        task.ContinueWith(x => { if (x.Status == TaskStatus.RanToCompletion) x.Result?.Dispose(); });

    // ---------- touchpad ----------

    void OnFrame(IntPtr device, TouchFrame frame)
    {
        if (!Ready || !_settings.Gestures) return;
        int fingers = frame.Fingers.Length;
        _lastReport[device] = Environment.TickCount64;
        _fingersOn.TryGetValue(device, out int before);
        _fingersOn[device] = fingers;
        // Fingers on the pad over a desktop in the overview are there to slide its lane, not to
        // look at it: no waiting to show its windows.
        if (fingers >= 2 && _overview != null) _overview.Dwell = null;
        // Three or more fingers just landed: take a picture of the screen now, while they
        // travel far enough for the swipe to be recognised.
        if (fingers >= 3 && before < 3 && !_overlay.Shown && _switch == null) StartTouchCapture();
        if (!_recognizers.TryGetValue(device, out var r)) _recognizers[device] = r = new GestureRecognizer(this);
        if (_activeDevice != IntPtr.Zero && _activeDevice != device && !r.Tracking) return;
        _activeDevice = device;
        // In the open overview two fingers slide another lane's row; elsewhere they scroll.
        r.TwoFingers = _overview is { Open: true };
        r.OnFrame(frame);
        if (!r.Tracking && fingers == 0) _activeDevice = IntPtr.Zero;
    }

    // A synthetic report, for the demo run on machines without a touchpad.
    public void Feed(TouchFrame frame) => Post(() => OnFrame((IntPtr)1, frame with { Time = Environment.TickCount64 }));

    bool EnsureGfx()
    {
        if (_gfx != null && !_gfx.DeviceLost) return true;
        RecoverGfx();
        return _gfx != null && !_gfx.DeviceLost;
    }

    public void Begin(GestureKind kind, Axis axis)
    {
        MarkActive();
        _ignoring = false;
        if (!EnsureGfx()) { _ignoring = true; return; }
        if (kind == GestureKind.Scroll)
        {
            if (!BeginRowScroll(axis)) _ignoring = true;
            return;
        }
        if (kind == GestureKind.Switch)
        {
            // Four fingers in the open overview move between desktops without leaving it.
            if (_overview is { Open: true, Drag: null, Going: null, App: null }) { BeginInnerSwipe(axis); return; }
            if (_overview != null || _switch is { Spring: null }) { _ignoring = true; return; }
            BeginSwitch(axis);
        }
        else BeginOverview();
    }

    public void Move(double dx, double dy)
    {
        if (_ignoring) return;
        if (_switch != null) MoveSwitch(dx, dy);
        else if (_overview?.Swipe != null) MoveInnerSwipe(dx, dy);
        else if (_overview?.Scroll != null) MoveRowScroll(dx);
        else if (_overview != null) MoveOverview(dy);
    }

    // How the swipe that just ended was reported, for the log.
    string Reported()
    {
        var r = _recognizers.Values.FirstOrDefault(x => x.Reports > 0);
        if (r == null) return "";
        return $" ({r.Reports} reports in {r.TrackedMs} ms, {(r.EndedBySilence ? "reports stopped" : "lift seen")}, up to {_touchpad.Late()} ms late, {_touchpad.Dropped} empty reports so far)";
    }

    public void End(double vx, double vy)
    {
        if (_ignoring) { _ignoring = false; return; }
        if (_switch != null) EndSwitch(vx, vy);
        else if (_overview?.Swipe is { Spring: null }) EndInnerSwipe(vx, vy);
        else if (_overview?.Scroll != null) EndRowScroll(vx);
        else if (_overview != null) EndOverview(vy);
    }

    // A picture of the screen taken in the background, for a gesture that may start soon.
    void StartTouchCapture()
    {
        MarkActive();
        DiscardTouchCapture();
        PrewarmNeighbors();
        var monitor = PointerMonitor().Monitor;
        var own = _overlay.Handle;
        _touchCaptureOf = _current;
        _touchCapture = Task.Run(() =>
        {
            long t0 = Environment.TickCount64;
            var p = Capture.ScreenWithout(monitor, own, out var keep);
            _captureMs = Environment.TickCount64 - t0;
            return (p, keep);
        });
    }

    // A picture taken ahead that no gesture used: free it once it is done.
    void DiscardTouchCapture()
    {
        var t = _touchCapture;
        _touchCapture = null;
        t?.ContinueWith(x => { if (x.Status == TaskStatus.RanToCompletion) x.Result.Pixels.Dispose(); });
    }

    long _captureMs;
    // How long the last swipe's first frame waited for the picture of the screen, for the log.
    public string CaptureNote = "";

    // The picture of the screen for a gesture that starts now; windows that asked to stay live
    // over it will be kept above the overlay.
    Pixels TakeTouchCapture()
    {
        long t0 = Environment.TickCount64;
        Pixels? snap = null;
        IntPtr keep = IntPtr.Zero;
        try
        {
            if (_touchCapture != null && _touchCaptureOf == _current && _touchCapture.Wait(150))
            {
                (snap, keep) = _touchCapture.Result;
                _touchCapture = null;
            }
        }
        catch { }
        DiscardTouchCapture();
        bool fresh = snap == null;
        snap ??= Capture.ScreenWithout(PointerMonitor().Monitor, _overlay.Handle, out keep);
        _overlay.Under = keep;
        CaptureNote = $"screen picture {(fresh ? "taken late" : $"taken in {_captureMs} ms")}, first frame waited {Environment.TickCount64 - t0} ms";
        return snap;
    }

    public void OpenOverviewFromMenu() => Post(OpenOverview);

    // The overview is open or a swipe is going on; read from other threads.
    public bool Busy => Volatile.Read(ref _overview) != null || Volatile.Read(ref _switch) != null;

    void OpenOverview()
    {
        if (!Ready || _overview != null || _switch != null || !EnsureGfx()) return;
        MarkActive();
        _touchCaptureOf = _current;
        BeginOverview();
        _overview!.Tracking = false;
        SettleOverview(1, 0);
    }

    // Win+Ctrl+arrow (see WinTab): the desktop beside you that way, in your lane or in the lane
    // above or below, as a swipe that goes all the way by itself.
    public void KeySwitch(Direction way) => Post(() => KeyStep(way));

    // Win and Ctrl are both down: a picture of the screen for the switch an arrow may start.
    public void KeysReady() => Post(() =>
    {
        if (Ready && !_overlay.Shown && _switch == null && _overview == null) StartTouchCapture();
    });

    void KeyStep(Direction way)
    {
        // A finger on the pad may be holding a file being dragged: only a swipe going on is in the way.
        if (!Ready || _recognizers.Values.Any(r => r.Tracking) || !EnsureGfx()) return;
        MarkActive();
        var axis = way is Direction.Left or Direction.Right ? Axis.Horizontal : Axis.Vertical;
        bool next = way is Direction.Right or Direction.Down;
        Outcome outcome;
        if (_overview != null)
        {
            if (_overview is not { Open: true, Drag: null, Going: null, App: null }) return;
            BeginInnerSwipe(axis);
            var sw = _overview.Swipe!;
            (outcome, double target, double speed) = sw.Track.Key(next);
            sw.Outcome = outcome;
            sw.Spring = new Spring(0, speed, target, _tuning.SwitchResponse);
            sw.SpringStart = Now;
        }
        else
        {
            if (_switch is { Spring: null }) return;
            BeginSwitch(axis);
            var s = _switch!;
            (outcome, double target, double speed) = s.Track.Key(next);
            s.Outcome = outcome;
            s.Spring = new Spring(0, speed, target, _tuning.SwitchResponse);
            s.SpringStart = Now;
        }
        Log.Write($"key {way}: {outcome}{(_overview != null ? " in the overview" : "")}");
    }

    void ToggleOverview()
    {
        Log.Write("overview asked for by a key");
        if (_overview != null) CloseOverview();
        else OpenOverview();
    }

    // Takes a screenshot of the whole screen, overlay included (demo runs only).
    public void Screenshot(string path) => Post(() =>
    {
        Render();
        DwmFlush();
        DwmFlush();
        var mi = PrimaryMonitor();
        using var p = Capture.Screen(mi.Monitor);
        using var bmp = new System.Drawing.Bitmap(p.Width, p.Height, p.Width * 4, System.Drawing.Imaging.PixelFormat.Format32bppRgb, p.Data);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        Log.Write($"screenshot {path}");
    });

    public void Snapshot() => Post(() => { MarkActive(); _lastSnapshot = 0; _current = Desktops.Current; Idle(forceSnapshot: true); });

    // Runs on the engine thread and hands back the result.
    public Task<T> Ask<T>(Func<T> f)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task;
    }

    // A new desktop at the end of a lane; returns the lanes as they are now.
    public LaneMap AddDesktop(int lane)
    {
        var made = Desktops.Create();
        if (made != Guid.Empty) { _lanes.Add(made, lane); _lanes.Made.Add(made); }
        SyncOrder();
        _lanes.Reconcile(Desktops.All(), Desktops.Current);
        Settings.SaveLanes(_lanes);
        return LaneMap.Load(_lanes.Save());
    }

    // For the demo run's log; call on the engine thread (through Ask).
    public int LaneOf(Guid desktop) => _lanes.Locate(desktop)?.Lane ?? -1;
    // The desktop beside this one that way, if any (demo runs only).
    public Guid? Beside(Direction way) => _lanes.Neighbor(_current, way);

    public string LanesText() => string.Join(" | ", _lanes.Lanes.Select(l => l.Desktops.Count)) + " desktops";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool UnhookWinEvent(IntPtr hook);

    sealed class MessageWindow : NativeWindow
    {
        readonly Engine _e;

        public MessageWindow(Engine e)
        {
            _e = e;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_INPUT:
                    try { _e._touchpad.OnInput(m.LParam); }
                    catch (Exception ex)
                    {
                        Log.Write($"input: {ex.Message}");
                        if (Gfx.IsDeviceLost(ex)) _e.RecoverGfx();
                    }
                    break;
                case WM_COMMAND_QUEUED:
                    while (_e._commands.TryDequeue(out var a))
                        try { a(); }
                        catch (Exception ex)
                        {
                            Log.Write($"command: {ex}");
                            if (Gfx.IsDeviceLost(ex)) _e.RecoverGfx();
                        }
                    break;
                case WM_DESKTOP_CHANGED:
                    _e.OnDesktopChanged();
                    break;
                case WM_DISPLAYCHANGE:
                    if (_e._gfx == null || _e._gfx.Software || _e._gfx.DeviceLost) _e.RecoverGfx();
                    break;
            }
            base.WndProc(ref m);
        }
    }
}
