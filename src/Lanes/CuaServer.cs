using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lanes.Core;

namespace Lanes;

// Optional stdio adapter. Keep one real driver connection for the lifetime of the
// transport, so its named sessions, snapshots, and input tokens still work.
sealed class CuaServer : IDisposable
{
    const string Guidance = "Start with lanes_layout for work across Windows desktops. Rows match Lanes. " +
        "Use one exact pid and window_id. Follow moved windows with a fresh read. Check front_on_desktop after launch. " +
        "For a human step pin this T3 thread first and use lanes_request_attention. " +
        "For HTTP(S) on another desktop, use lanes_invoke or a complete unfiltered get_window_state " +
        "with tree_format=elements, full_output=true and one page token per action. " +
        "If refused, inspect the window and find a background alternative. Never retry in the foreground automatically. ";
    const string Permission = "Only when the user explicitly requests visible control for this action. " +
        "Pin the calling T3 thread before taking focus. For human steps use lanes_request_attention instead. Never use as a fallback.";
    readonly Process _driver;
    readonly CuaCursor _cursor;
    readonly StreamWriter _output;
    // Only the latest read of a window can authorize a click, even when two
    // agents on this connection observe and act on it in different sessions.
    readonly Dictionary<AgentTarget, (string Session, Guid Desktop, IntPtr Renderer, AgentSnapshot? Snapshot, string? LocalId)> _pages = new();
    readonly Dictionary<(string Session, AgentTarget Target), (Guid Desktop, Native.RECT Rect)> _positions = new();

    public CuaServer(StreamWriter output, bool grantProfile)
    {
        _output = output;
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Cua", "cua-driver", "bin", "cua-driver.exe");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            CreateNoWindow = true, ArgumentList = { "mcp" }
        };
        if (grantProfile) { start.ArgumentList.Add("--grant"); start.ArgumentList.Add("existing-profile"); }
        _driver = Process.Start(start) ?? throw new IOException("Cannot start Cua Driver.");
        _driver.StandardInput.NewLine = "\n";
        _cursor = new CuaCursor(_driver.Id);
    }

    public void Dispose()
    {
        _driver.StandardInput.Close();
        _cursor.Dispose();
        _driver.Dispose();
    }

    static JsonObject Error(JsonObject request, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone(),
        ["result"] = AgentServer.Result(new { error = message, automatic_foreground_retry = false }, true)
    };

    // Posted Chromium clicks briefly activate the window even when marked as
    // background by Cua. Use an accessibility action on the actual page.
    JsonObject Invoke(JsonObject request, JsonObject args, AgentTarget target, Guid desktop, AgentElement element, IntPtr renderer)
    {
        var read = AgentInput.Observation(args, target);
        AgentPage.Invoke(target, desktop, element, renderer);
        // Keep both forms of the reply consistent with Cua's click schema.
        var result = AgentServer.Result(new { effect = "unverifiable", route = "accessibility",
            delivery = new { mode = "background", delivered_count = 1 } });
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["result"] = result };
        if (read == null) return reply;
        var after = Route(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = "get_window_state", ["arguments"] = read }
        });
        if (after?["result"]?["content"] is JsonArray content)
        {
            content.Insert(0, new JsonObject { ["type"] = "text",
                ["text"] = "Lanes sent one accessibility action. Check the observed effect before any retry." });
            return after;
        }
        return reply;
    }

    public JsonObject? Route(JsonObject request)
    {
        string? method = (string?)request["method"];
        var parameters = request["params"] as JsonObject;
        string name = method == "tools/call" ? (string?)parameters?["name"] ?? "" : "";
        var args = parameters?["arguments"] as JsonObject ?? new();
        if (name.StartsWith("lanes_", StringComparison.Ordinal))
        {
            if (name is "lanes_invoke" or "lanes_move_window" or "lanes_control" or "lanes_request_attention" &&
                args["pid"] is JsonValue proc && proc.TryGetValue<uint>(out uint owner) &&
                args["window_id"] is JsonValue handle && handle.TryGetValue<long>(out long id))
                _pages.Remove(new AgentTarget(owner, id));
            return AgentServer.Reply(request);
        }
        string session = (string?)args["session"] ?? "";
        if (name == "end_session")
        {
            foreach (var key in _pages.Where(p => p.Value.Session == session).Select(p => p.Key).ToArray()) _pages.Remove(key);
            foreach (var key in _positions.Keys.Where(k => k.Session == session).ToArray()) _positions.Remove(key);
        }

        BackgroundWindow? guard = null;
        AgentTarget? reading = null;
        AgentTarget? local = null;
        AgentInput? input = null;
        IntPtr renderer = IntPtr.Zero;
        Guid? desktop = null;
        bool currentOnly = false;
        if (name != "")
        {
            try
            {
                var plan = input = AgentInput.Plan(name, args);
                if (plan.Error != null) return Error(request, plan.Error);
                if (ThreadPin.Required && plan.Foreground)
                {
                    if (name == "bring_to_front")
                        return Error(request, "Use lanes_request_attention with the exact window and desktop. " + ThreadPin.Hint);
                    ThreadPin.Title(args);
                }
                args.Remove(ThreadPin.Link);
                if (plan.Foreground || name.StartsWith("browser_", StringComparison.Ordinal)) _pages.Clear();
                if (name == "get_window_state" && args["pid"] != null && args["window_id"] != null &&
                    (bool?)args["include_accessibility_tree"] != false)
                    reading = new AgentTarget((uint)args["pid"]!, (long)args["window_id"]!);
                if (plan.Target is { } checkedTarget && _positions.TryGetValue((session, checkedTarget), out var seen))
                {
                    var h = (IntPtr)checkedTarget.Window;
                    if (!Native.GetWindowRect(h, out var frame) || !frame.Equals(seen.Rect) ||
                        Desktops.WindowDesktop(h) != seen.Desktop)
                        return Error(request, "Window moved. Refresh lanes_layout and get_window_state for the same pid and window_id. Leave it where the user put it.");
                }
                if ((plan.Target ?? reading) is { } window &&
                    Native.ClassName((IntPtr)window.Window).StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal))
                {
                    _pages.Remove(window, out var previous);
                    AgentDesktops.Read();
                    var h = (IntPtr)window.Window;
                    if (!BackgroundWindow.Local(h))
                    {
                        desktop = Desktops.WindowDesktop(h);
                        renderer = AgentPage.ObservedRenderer(window);
                        if (reading != null) args["tree_format"] ??= "elements";
                        else
                        {
                            if (previous.Snapshot != null && (previous.Desktop != desktop || previous.Renderer != renderer))
                                return Error(request, "Target desktop or tab changed. Refresh get_window_state.");
                            var element = AgentSnapshot.Resolve(name, args, previous.Session == session ? previous.Snapshot : null);
                            if (element != null) return Invoke(request, args, window, desktop.Value, element, previous.Renderer);
                        }
                    }
                    else if (reading != null)
                    {
                        currentOnly = true;
                        desktop = Desktops.WindowDesktop(h);
                    }
                    else
                    {
                        if (previous.Snapshot != null)
                            return Error(request, "The user entered the target desktop. Refresh get_window_state.");
                        // Cua can retain a token after Lanes drops its tree.
                        // Only pass a token through after a direct local read.
                        var action = name == "run_steps" ? AgentInput.SingleStep(args).Args : args;
                        if (action["element_token"] is { } token &&
                            (previous.LocalId is not { Length: > 0 } id || session != previous.Session ||
                             previous.Desktop != Desktops.WindowDesktop(h) ||
                             !token.GetValue<string>().StartsWith(id + ":", StringComparison.Ordinal)))
                            return Error(request, "Read get_window_state on the current desktop before using a Chromium token.");
                        currentOnly = true;
                    }
                }
                if (plan.Target is { } target)
                {
                    guard = BackgroundWindow.Acquire(target, expected: desktop, currentOnly: currentOnly);
                    if (guard == null) local = target;
                }
            }
            catch (Exception ex)
            {
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone(),
                    ["result"] = AgentServer.Failure(ex) };
            }
        }

        JsonObject? Exchange()
        {
            // Reads never move the cursor. An explicitly visible action has no
            // background target and releases any previous desktop constraint.
            if (input is { HasWrites: true }) _cursor.Follow(input.Target, name == "set_window_frame");
            // A batch can observe windows other than its action target. An
            // indirect observation can revise the driver's tree without giving
            // us a replacement token set. Require another direct read.
            if (name is "run_steps" or "verify_state" or "get_accessibility_tree" ||
                name == "get_window_state" && reading == null && (bool?)args["include_accessibility_tree"] != false)
                _pages.Clear();
            _driver.StandardInput.WriteLine(request.ToJsonString());
            _driver.StandardInput.Flush();
            if (request["id"] == null) return null;
            while (true)
            {
                string line = _driver.StandardOutput.ReadLine() ?? throw new EndOfStreamException("Cua Driver exited.");
                var reply = JsonNode.Parse(line)!.AsObject();
                if (reply["method"] == null && JsonNode.DeepEquals(request["id"], reply["id"])) return reply;
                _output.WriteLine(line); // progress and log notifications
            }
        }
        JsonObject? reply;
        try
        {
            if (local is { } current)
            {
                var h = (IntPtr)current.Window;
                return BackgroundWindow.Exclusive(h, () =>
                    Native.GetWindowThreadProcessId(h, out uint pid) != 0 && pid == current.Pid && BackgroundWindow.Local(h)
                        ? Exchange() : Error(request, "Window moved. Refresh lanes_layout."));
            }
            reply = Exchange();
        }
        catch (InvalidOperationException e) { return Error(request, e.Message); }
        finally { guard?.Dispose(); }

        if (reply?["result"] is not JsonObject result) return reply;
        if (reading is { } read && desktop is { } source &&
            (currentOnly || renderer != IntPtr.Zero && AgentPage.ObservedRenderer(read) == renderer) &&
            result["structuredContent"] is JsonObject snapshot &&
            (uint?)snapshot["pid"] == read.Pid && (long?)snapshot["window_id"] == read.Window)
        {
            try
            {
                if (_pages.Count >= 16) _pages.Remove(_pages.Keys.First());
                _pages[read] = currentOnly
                    ? (session, source, renderer, null, (string?)snapshot["snapshot_id"])
                    : (session, source, renderer, AgentSnapshot.Read(snapshot, args["query"] != null), null);
            }
            catch (Exception) { /* A partial tree remains readable, but cannot authorize a click. */ }
        }
        // The raw driver suggests retrying refused background input in the
        // foreground. Its server-wide instructions conflict with this adapter.
        if (method == "initialize") result["instructions"] = Guidance +
            "Use the same session label throughout. Send one immediate action and check its effect.";
        if (method == "tools/list" && result["tools"] is JsonArray tools)
        {
            foreach (var tool in tools.OfType<JsonObject>())
            {
                var nameOfTool = (string?)tool["name"] ?? "";
                if (nameOfTool is "list_windows" or "get_window_state")
                    tool["description"] = Guidance + (string?)tool["description"];
                if (!AgentInput.NeedsPolicy(nameOfTool) || tool["inputSchema"]?["properties"] is not JsonObject props)
                    continue;
                props[AgentInput.Consent] = new JsonObject
                    { ["type"] = "boolean", ["default"] = false, ["description"] = Permission };
                if (ThreadPin.Required) props[ThreadPin.Link] = JsonSerializer.SerializeToNode(ThreadPin.Schema);
                props.Remove("foreground_fallback");
                if (props["delivery_mode"] is JsonObject mode)
                {
                    mode["default"] = "background";
                    mode["description"] = "Use background. Foreground also requires lanes_allow_focus for this call.";
                }
                tool["description"] = nameOfTool switch
                {
                    "run_steps" => Guidance + "Use one immediate {tool, args} action. Only read-only checks may be batched. " +
                        "Add observe:{} for changes. " +
                        "Use element_token from get_window_state. Automatic foreground retries are off.",
                    "launch_app" => "May interrupt the user even if minimized. Use lanes_layout and lanes_launch " +
                        "for background work. Only launch directly if the user asked for visible control.",
                    "bring_to_front" when ThreadPin.Required => "Use lanes_request_attention instead. " + ThreadPin.Hint,
                    "run_script" or "replay_trajectory" or "bring_to_front" => "May interrupt the user. " +
                        "Use run_steps for background work. " + (string?)tool["description"],
                    _ => Guidance + (string?)tool["description"]
                };
            }
            foreach (var tool in AgentServer.Tools()) tools.Add(tool);
        }

        if (result["content"] is JsonArray content)
        {
            void Note(string note) => content.Add(new JsonObject { ["type"] = "text", ["text"] = note });
            if (name == "get_window_state" && result["isError"]?.GetValue<bool>() != true &&
                args["pid"] is JsonValue proc && proc.TryGetValue<uint>(out uint process) &&
                args["window_id"] is JsonValue handle && handle.TryGetValue<long>(out long window))
            {
                var h = (IntPtr)window;
                try
                {
                    var map = AgentDesktops.Read();
                    if (Native.GetWindowThreadProcessId(h, out uint pid) != 0 && pid == process &&
                        Native.GetWindowRect(h, out var rect) && map.Find(Desktops.WindowDesktop(h)) is { } at)
                    {
                        if (_positions.Count >= 64) _positions.Remove(_positions.Keys.First());
                        _positions[(session, new AgentTarget(pid, window))] = (at.Id, rect);
                        var location = new { desktop = at.Number, desktop_id = at.Id, current = at.Number == map.CurrentDesktop };
                        Note("Lanes " + JsonSerializer.Serialize(location));
                        if (result["structuredContent"] is JsonObject observed)
                            observed["lanes"] = JsonSerializer.SerializeToNode(location);
                    }
                }
                catch (Exception) { Note("Lanes layout unavailable. Ask lanes_layout for current state."); }
            }
            if (name == "list_windows")
            {
                try
                {
                    var state = result["structuredContent"];
                    if (state?["windows"] is JsonArray wins)
                    {
                        var map = AgentDesktops.Read();
                        var cells = map.Rows.Select(row => row.Select(d => d.Number));
                        var places = wins.OfType<JsonObject>().Select(w =>
                        {
                            if (!long.TryParse(w["window_id"]?.ToString(), out long n)) return null;
                            var hwnd = (IntPtr)n;
                            Native.GetWindowThreadProcessId(hwnd, out uint pid);
                            if (pid == 0 || pid.ToString() != w["pid"]?.ToString()) return null;
                            int? desktop = map.Find(Desktops.WindowDesktop(hwnd))?.Number;
                            return new { window_id = n, desktop };
                        }).Where(p => p != null).ToArray();
                        var layout = new { rows = cells, current_desktop = map.CurrentDesktop, windows = places };
                        Note("Lanes " + JsonSerializer.Serialize(layout));
                        if (state is JsonObject response) response["lanes"] = JsonSerializer.SerializeToNode(layout);
                    }
                }
                catch (Exception) { Note("Lanes layout unavailable. Ask lanes_layout for current state."); }
            }
            if (guard != null)
            {
                Note($"Lanes background window: {guard.Status}.");
                if (guard.Status != "guarded")
                {
                    result["isError"] = true;
                    Note("Input may already have reached the app. Do not repeat it. Read the window again.");
                }
            }
        }
        return reply;
    }
}
