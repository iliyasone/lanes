using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// Only the local operator can register a command. No executable path, shell
// string, URL or extra arguments are accepted from an MCP caller.
static class AgentLaunch
{
    sealed record Entry(string Path, string[]? Arguments);
    static Dictionary<string, Entry> Applications()
    {
        string path = Environment.GetEnvironmentVariable("LANES_AGENT_APPS") ??
            Path.Combine(Log.Dir, "agent-apps.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path), AgentServer.Json) ?? new()
            : new();
    }

    public static string[] Names()
    {
        try { return Applications().Keys.Order().ToArray(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // A missing or broken optional launch list must not disable the map.
            return [];
        }
    }

    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);

    static IntPtr MainWindow(uint pid)
    {
        var handles = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            // WinForms creates a second, zero-sized broadcast window even
            // before it creates the form. It never belongs in Task View.
            if (GetWindowThreadProcessId(window, out uint app) != 0 && app == pid && AppWindows.IsAppKind(window)
                && GetWindowRect(window, out var rect) && rect.Width >= 40 && rect.Height >= 40)
                handles.Add(window);
            return true;
        }, IntPtr.Zero);
        if (handles.Count > 1) throw new InvalidOperationException("Several windows appeared. No window selected.");
        return handles.FirstOrDefault();
    }

    public static object Start(string name, Guid destination)
    {
        var map = AgentDesktops.Read();
        if (map.Find(destination) is not { } to || to.Number == map.CurrentDesktop)
            throw new InvalidOperationException("Select a different desktop from lanes_layout.");
        if (!Applications().TryGetValue(name, out var entry) || !Path.IsPathFullyQualified(entry.Path)
            || !entry.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(entry.Path))
            throw new InvalidOperationException("Select an installed app from background_apps in lanes_layout.");
        string executable = Path.GetFileNameWithoutExtension(entry.Path);
        // Match the scope of the running-instance check across MCP processes.
        using var gate = new Mutex(true, $@"Local\Lanes.Launch.{executable.ToUpperInvariant()}", out bool created);
        if (!created) throw new InvalidOperationException("Another launch of this app is in progress.");
        try { return Launch(entry, executable, to); }
        finally { gate.ReleaseMutex(); }
    }

    static object Launch(Entry entry, string executable, AgentDesktop to)
    {
        Guid destination = to.Id;
        var running = Process.GetProcessesByName(executable);
        foreach (var existing in running) existing.Dispose();
        if (running.Length != 0)
            throw new InvalidOperationException("An instance is already running. Use its window to avoid activation.");
        var start = new ProcessStartInfo(entry.Path)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(entry.Path)!
        };
        foreach (var arg in entry.Arguments ?? []) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("Failed to start background app.");
        var clock = Stopwatch.StartNew();
        uint pid = (uint)process.Id;
        IntPtr h = IntPtr.Zero;
        void Wait(Func<bool> ready)
        {
            while (true)
            {
                if (process.HasExited || clock.ElapsedMilliseconds > 8000 ||
                    h != IntPtr.Zero && (GetWindowThreadProcessId(h, out uint owner) == 0 || owner != pid || GetForegroundWindow() == h))
                    throw new InvalidOperationException($"Launch of PID {pid} not verified. Inspect lanes_layout before retrying.");
                if (ready()) return;
                Thread.Sleep(25);
            }
        }

        // A hidden HWND has no Task View entry. Let the shell register it
        // minimized without activation, then show only on the verified desktop.
        Wait(() => (h = MainWindow(pid)) != IntPtr.Zero);
        return BackgroundWindow.Exclusive(h, () =>
        {
            if (!IsWindowVisible(h)) ShowWindowAsync(h, SW_SHOWMINNOACTIVE);
            Wait(() => IsWindowVisible(h) && IsIconic(h) && Desktops.CanMove(h));
            if (Desktops.Current == destination) throw new InvalidOperationException("Target is now the current desktop.");
            AgentDesktops.Move(h, pid, Desktops.WindowDesktop(h), destination);
            Wait(() => Desktops.WindowDesktop(h) == destination && !Desktops.OnCurrent(h));
            ShowWindowAsync(h, SW_SHOWNOACTIVATE);
            Wait(() => !IsIconic(h) && IsWindowVisible(h) && CloakedByShell(h) && !Desktops.OnCurrent(h)
                && Desktops.WindowDesktop(h) == destination);
            return new { pid, window_id = h.ToInt64(), desktop = to.Number, desktop_id = destination };
        });
    }
}
