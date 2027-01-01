"""Exercise the installed Cua Driver against our own offscreen window, on Windows.
python tests/windows-driver-smoke.py out/Lanes.exe   (requires pywin32 and two Lanes desktops)
"""
import ctypes
import json
import os
import pathlib
import subprocess
import sys
import tempfile
import threading
import time
import win32api
import win32con as wc
import win32event
import win32gui as gui
import win32process
import win32com.client


def fixture():
    count = 0
    activated = False
    confirm = False

    def messages(h, msg, wp, lp):
        nonlocal count, activated, renderer, confirm
        if msg == wc.WM_ACTIVATEAPP and wp:
            activated = True
            gui.SetWindowText(h, "Unexpected activation")
        if msg == wc.WM_LBUTTONUP and not activated:
            gui.SetWindowText(h, "Canvas received")
            return 0
        if msg == wc.WM_COMMAND and wp & 0xffff == 100:
            count += 1
            gui.SetWindowText(button, "Received %d" % count)
            if confirm:
                # The owner's modal loop outlives SendMessageTimeout. A real
                # dialog would also take focus, so use a nonactivating popup.
                confirm = False
                enabled = gui.IsWindowEnabled(h)
                gui.EnableWindow(h, False)
                popup = gui.SendMessage(h, wc.WM_APP + 3, 0, 0)
                until = time.monotonic() + 8
                while gui.IsWindow(popup) and time.monotonic() < until:
                    gui.PumpWaitingMessages()
                    time.sleep(.01)
                if enabled:
                    gui.EnableWindow(h, True)
            return 0
        if msg == wc.WM_APP + 5:
            confirm = True
            return 0
        if msg == wc.WM_APP + 3:
            # The caller creates this popup during a guard. It is modeless and
            # won't re-enable its owner when it goes away.
            popup = gui.CreateWindow("STATIC", "Popup", wc.WS_POPUP,
                                     -18000, -18000, 100, 50, h, 0, window.hInstance, None)
            gui.ShowWindow(popup, wc.SW_SHOWNOACTIVATE)
            return popup
        if msg == wc.WM_APP + 4:
            if renderer:
                gui.DestroyWindow(renderer)
            renderer = gui.CreateWindow("Chrome_RenderWidgetHostHWND", "", wc.WS_VISIBLE | wc.WS_CHILD,
                                        210, 10, 80, 100, h, 0, window.hInstance, None)
            return renderer
        if msg == wc.WM_DESTROY:
            gui.PostQuitMessage(0)
            return 0
        return gui.DefWindowProc(h, msg, wp, lp)

    renderer = 0
    window = gui.WNDCLASS()
    window.hInstance = win32api.GetModuleHandle(None)
    window.lpszClassName = "Chrome_WidgetWin_33" if "--chromium" in sys.argv else "LanesInputTest"
    window.lpfnWndProc = messages
    cls = gui.RegisterClass(window)
    style = 0 if "--canvas" in sys.argv else wc.WS_EX_APPWINDOW
    h = gui.CreateWindowEx(style, cls, "Lanes input test", wc.WS_OVERLAPPEDWINDOW,
                           -18000, -18000, 480, 250, 0, 0, window.hInstance, None)
    button = edit = 0
    if "--chromium" in sys.argv:
        w = gui.WNDCLASS()
        w.hInstance = window.hInstance
        w.lpszClassName = "Chrome_RenderWidgetHostHWND"
        w.lpfnWndProc = gui.DefWindowProc
        gui.RegisterClass(w)
        gui.SendMessage(h, wc.WM_APP + 4, 0, 0)
    if "--canvas" not in sys.argv:
        def add(kind, name, extra, y, key):
            return gui.CreateWindow(kind, name, wc.WS_VISIBLE | wc.WS_CHILD | extra,
                                    15, y, 150, 35, h, key, window.hInstance, None)
        button = add("BUTTON", "Receive", wc.BS_PUSHBUTTON, 12, 100)
        edit = add("EDIT", "Example", wc.WS_BORDER, 55, 101)
        add("EDIT", "", wc.ES_PASSWORD, 100, 102)
        add("BUTTON", "Disabled", wc.WS_DISABLED, 150, 103)
    gui.ShowWindow(h, wc.SW_SHOWNOACTIVATE)
    print(h, button, edit, flush=True)
    threading.Thread(target=lambda: (sys.stdin.buffer.read(1), gui.PostMessage(h, wc.WM_CLOSE, 0, 0)),
                     daemon=True).start()
    gui.PumpMessages()


def start(*args, env=None):
    return subprocess.Popen(args, creationflags=subprocess.CREATE_NO_WINDOW,
                            stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8", env=env)


def control_text(window):
    buffer = ctypes.create_unicode_buffer(112)
    ctypes.windll.user32.SendMessageW(window, wc.WM_GETTEXT, len(buffer), buffer)
    return buffer.value


def call(server, method, params, *, check=True):
    request = {"jsonrpc": "2.0", "id": 7, "method": method, "params": params}
    if method.startswith("notifications/"):
        del request["id"]
    server.stdin.write(json.dumps(request) + "\n")
    server.stdin.flush()
    if "id" not in request:
        return
    while True:
        line = server.stdout.readline()
        if not line:
            raise RuntimeError("Server exited")
        reply = json.loads(line)
        if reply.get("id") == 7:
            break
    result = reply["result"]
    if check and result.get("isError"):
        raise RuntimeError(str(result.get("content", ""))[:360])
    return result


def open_driver(exe, env=None):
    driver = start(exe, "--cua-mcp", env=env)
    call(driver, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                "clientInfo": {"name": "lanes-smoke", "version": "1"}})
    call(driver, "notifications/initialized", {})
    tools = call(driver, "tools/list", {})["tools"]
    assert {"lanes_layout", "lanes_move_window", "lanes_request_attention", "get_window_state"} <= {t["name"] for t in tools}
    return driver


def cursor_layer(driver):
    # Locate only the driver spawned by our test, not another agent's layer.
    wmi = win32com.client.GetObject("winmgmts:")
    pids = {p.ProcessId for p in wmi.ExecQuery(
        "SELECT ProcessId FROM Win32_Process WHERE Name='cua-driver.exe' AND ParentProcessId=%d" % driver.pid)}
    h = 0
    while True:
        h = gui.FindWindowEx(0, h, "Cua.AgentCursorOverlay", None)
        assert h, "Missing test driver's cursor layer"
        if win32process.GetWindowThreadProcessId(h)[1] in pids:
            return h


def expect_clip(layer, clipped):
    region = ctypes.windll.gdi32.CreateRectRgn(0, 0, 1, 1)
    assert region
    try:
        for _ in range(60):
            kind = ctypes.windll.user32.GetWindowRgn(layer, region)
            if gui.IsWindow(layer) and kind == (wc.NULLREGION if clipped else 0):
                return
            time.sleep(.025)
        raise AssertionError("Cursor region %d, expected clipped=%s" % (kind, clipped))
    finally:
        ctypes.windll.gdi32.DeleteObject(region)


def run(exe):
    with tempfile.TemporaryDirectory() as temp:
        # Use only the local compiler. The test program starts hidden and exits
        # even if the test is interrupted before closing its window.
        program = pathlib.Path(temp) / ("LanesLaunchTest%d.exe" % os.getpid())
        csc = pathlib.Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
        subprocess.run([csc, "/nologo", "/target:winexe", "/out:" + str(program),
                        "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll", "/r:Accessibility.dll",
                        pathlib.Path(__file__).with_name("LaunchFixture.cs")], check=True, timeout=12)
        config = pathlib.Path(temp) / "agent-apps.json"
        config.write_text(json.dumps({"test": {"path": str(program)}}), encoding="utf-8")
        # A local verifier stands in for T3. Never request focus during this test.
        check = pathlib.Path(temp) / "pin.py"
        check.write_text('import sys\nif sys.argv[2].endswith("1"): print("Pinned")\n')
        driver = open_driver(exe, dict(os.environ, LANES_T3_PIN_CHECK=str(check)))
        try:
            tools = {t["name"]: t["inputSchema"] for t in call(driver, "tools/list", {})["tools"]}
            assert "lanes_thread" in tools["lanes_request_attention"]["required"]
            assert "lanes_thread" in tools["launch_app"]["properties"]
            prefix = "t3-thread://v2/11111111-1111-1111-1111-111111111111/22222222-2222-2222-2222-22222222222"
            args = dict(pid=0, window_id=0, desktop_id=prefix[-35:] + "1", reason="Sign in")

            def refusal(name, **kw):
                reply = call(driver, "tools/call", {"name": name, "arguments": kw}, check=False)
                assert reply["isError"]
                return reply["structuredContent"]["error"]

            assert "Pin this thread" in refusal("lanes_request_attention", **args, thread_title="Unverified")
            assert "not verified" in refusal("lanes_request_attention", **args, lanes_thread=prefix+"2")
            assert "Target changed" in refusal("lanes_request_attention", **args, lanes_thread=prefix+"1")
            opaque = prefix.rsplit("/", 1)[0] + "/thread:delegated-task:command%3Amcp%3A1"
            assert "Target changed" in refusal("lanes_request_attention", **args, lanes_thread=opaque)
            assert "Pin this thread" in refusal("lanes_request_attention", **args, lanes_thread=opaque + ";x")
            assert refusal("lanes_invoke", document="https://example.org/", label="Missing window")
            assert "lanes_request_attention" in refusal("bring_to_front", pid=0, lanes_allow_focus=True)
            assert "not verified" in refusal("launch_app", lanes_allow_focus=True, lanes_thread=prefix+"2")
            print("Required a verified T3 pin before a handoff or visible control", flush=True)
        finally:
            driver.stdin.close()
            driver.wait(5)
        exercise(exe, config)


def exercise(exe, config):
    driver = open_driver(exe, dict(os.environ, LANES_AGENT_APPS=str(config)))
    child = canvas = chromium = None
    session = "lanes-check-" + str(os.getpid())

    def tool(name, **args):
        if not name.startswith("lanes_"):
            args["session"] = session
        return call(driver, "tools/call", {"name": name, "arguments": args})

    def lanes(name, **args):
        return json.loads(tool("lanes_" + name, **args)["content"][0]["text"])

    try:
        screen = lanes("layout")
        desktops = {d["number"]: d["id"] for row in screen["rows"] for d in row}
        current = screen["current_desktop"]
        other = next((n for n in desktops if desktops[n] == screen.get("empty_desktop_id")),
                     next(n for n in desktops if n != current))
        print("Layout", [[d["number"] for d in row] for row in screen["rows"]], "current", current, flush=True)
        child = start(sys.executable, str(pathlib.Path(__file__).resolve()), "--fixture")
        h, button, edit = map(int, child.stdout.readline().split())
        target = {"pid": child.pid, "window_id": h}
        time.sleep(.25)
        assert gui.GetForegroundWindow() != h
        style = gui.GetWindowLong(h, wc.GWL_EXSTYLE)
        dest = desktops[other]
        moved = lanes("move_window", **target, from_id=desktops[current], to_id=dest)
        assert moved["desktop"] == other
        assert tool("list_windows", pid=child.pid)["structuredContent"]["lanes"]["current_desktop"] == current
        print("Moved only the test window to", other, flush=True)
        # Closing a control pipe, including on client death, must re-enable the window.
        guard = start(exe, "--background-window", str(child.pid), str(h), dest, str(button))
        try:
            ack = guard.stdout.readline().strip()
            assert ack == "ready", ack
            assert gui.IsWindowEnabled(h) and not gui.IsWindowEnabled(button)
            assert gui.GetWindowLong(h, wc.GWL_EXSTYLE) & wc.WS_EX_NOACTIVATE
            assert gui.IsWindowEnabled(edit)
            assert any(w["window_id"] == h and w["busy"] for w in lanes("layout")["windows"])
            move = dict(target, from_id=dest, to_id=desktops[current])
            assert call(driver, "tools/call", {"name":"lanes_move_window","arguments":move}, check=False)["isError"]
            reservation = win32event.OpenMutex(wc.SYNCHRONIZE, False, "Global\\Lanes.WindowGuard.%d" % guard.pid)
            reservation.Close()
            busy = start(exe, "--background-window", str(child.pid), str(h), dest, str(button))
            assert "in progress" in busy.communicate(timeout=4)[0] and busy.returncode != 0
        finally:
            guard.stdin.close()
            guard.wait(5)
        assert guard.stdout.readline().strip() == "guarded" and gui.IsWindowEnabled(h) and gui.IsWindowEnabled(button)
        assert gui.GetWindowLong(h, wc.GWL_EXSTYLE) == style
        print("Recovered from closed control pipe", flush=True)

        # Simulate a modal owner without ever making a real dialog foreground.
        gui.EnableWindow(h, False)
        try:
            assert call(driver, "tools/call", {"name":"lanes_move_window","arguments":move}, check=False)["isError"]
        finally:
            gui.EnableWindow(h, True)
        guard = start(exe, "--background-window", str(child.pid), str(h), dest, str(button))
        try:
            assert guard.stdout.readline().strip() == "ready"
            # Lose the guard while its caller still has an action outstanding.
            gui.EnableWindow(button, True)
            for _ in range(50):
                if gui.IsWindowEnabled(button) and gui.GetWindowLong(h, wc.GWL_EXSTYLE) == style:
                    break
                time.sleep(.025)
            assert gui.IsWindowEnabled(h) and gui.IsWindowEnabled(button) and guard.poll() is None
            blocked = call(driver, "tools/call", {"name":"lanes_move_window","arguments":move}, check=False)
            assert blocked["isError"] and "in progress" in str(blocked["content"])
        finally:
            guard.stdin.close()
            guard.wait(5)
        assert guard.stdout.readline().strip() == "target_changed"
        print("Returned input while still excluding moves", flush=True)

        guard = start(exe, "--background-window", str(child.pid), str(h), dest, str(button))
        try:
            assert guard.stdout.readline().strip() == "ready"
            popup = gui.SendMessage(h, wc.WM_APP + 3, 0, 0)
            assert popup and gui.IsWindow(popup)
        finally:
            guard.stdin.close()
            guard.wait(5)
        assert guard.stdout.readline().strip() == "target_changed"
        gui.SendMessage(popup, wc.WM_CLOSE, 0, 0)
        assert gui.IsWindowEnabled(h) and gui.IsWindowEnabled(button)
        print("Recovered from new modeless popup", flush=True)

        args = dict(target, desktop_id=dest)
        controls = lanes("controls", **args)["controls"]
        assert {c["control_id"] for c in controls} == {button, edit}, controls
        assert next(c for c in controls if c["control_id"] == button)["label"] == "Receive"
        for invalid in [gui.GetDlgItem(h, 103), gui.GetDlgItem(h, 102), h]:
            bad = dict(args, control_id=invalid, action="click")
            assert call(driver, "tools/call", {"name":"lanes_control","arguments":bad}, check=False)["isError"]
        assert lanes("control", **args, control_id=button, action="click")["status"] == "guarded"
        assert control_text(button) == "Received 1", "button did not receive exactly one click"
        print("One button click", flush=True)
        gui.SendMessage(h, wc.WM_APP + 5, 0, 0)
        dialog = dict(args, control_id=button, action="click")
        result = call(driver, "tools/call", {"name":"lanes_control","arguments":dialog}, check=False)
        assert result["isError"] and result["structuredContent"]["delivery"] == "unknown"
        popup = gui.GetWindow(h, 6)  # GW_ENABLEDPOPUP
        assert popup and popup != h and gui.GetWindow(popup, wc.GW_OWNER) == h
        try:
            assert not gui.IsWindowEnabled(h) and gui.IsWindowEnabled(button)
            assert gui.GetWindowLong(h, wc.GWL_EXSTYLE) == style
        finally:
            gui.PostMessage(popup, wc.WM_CLOSE, 0, 0)
        for _ in range(60):
            if gui.IsWindowEnabled(h):
                break
            time.sleep(.025)
        assert gui.IsWindowEnabled(h) and control_text(button) == "Received 2"
        print("Only the dialog re-enabled its owner after a send timeout", flush=True)
        value = "Фоновый ввод"
        assert lanes("control", **args, control_id=edit, action="set_value", value=value)["status"] == "guarded"
        assert control_text(edit) == value
        assert gui.IsWindowEnabled(edit) and gui.IsWindowEnabled(button) and gui.IsWindowEnabled(h)
        assert not gui.IsWindowEnabled(gui.GetDlgItem(h, 103))
        assert gui.GetWindowText(h) == "Lanes input test", "WM_ACTIVATEAPP during control input"
        assert lanes("layout")["current_desktop"] == current
        print("Native controls verified without WM_ACTIVATEAPP", flush=True)

        canvas = start(sys.executable, str(pathlib.Path(__file__).resolve()), "--fixture", "--canvas")
        root, _, _ = map(int, canvas.stdout.readline().split())
        target = {"pid": canvas.pid, "window_id": root}
        time.sleep(.2)
        step = {"tool": "click", "args": {"x": 260, "y": 156}}
        delayed = dict(target, session=session, steps=[step, step], delay_ms=1000)
        refusal = call(driver, "tools/call", {"name":"run_steps","arguments":delayed}, check=False)
        assert refusal["isError"] and "one immediate action" in str(refusal["content"])
        assert gui.GetWindowText(root) == "Lanes input test" and gui.IsWindowEnabled(root)
        second = lanes("move_window", **target, from_id=desktops[current], to_id=dest)
        assert second["front_on_desktop"], [(w["window_id"] in [root, h], w["front_on_desktop"],
            bool(gui.GetWindowLong(w["window_id"], wc.GWL_EXSTYLE) & wc.WS_EX_TOPMOST)) for w in
            lanes("layout")["windows"] if w.get("desktop") == other]
        def in_front(window):
            return next(w["front_on_desktop"] for w in lanes("layout")["windows"] if w["window_id"] == window)
        assert in_front(root) and not in_front(h)
        assert lanes("move_window", pid=child.pid, window_id=h, from_id=dest, to_id=dest)["front_on_desktop"]
        assert in_front(h) and not in_front(root)
        assert not gui.GetWindowLong(h, wc.GWL_EXSTYLE) & wc.WS_EX_TOPMOST
        assert lanes("move_window", **target, from_id=dest, to_id=dest)["front_on_desktop"]
        assert not gui.GetWindowLong(root, wc.GWL_EXSTYLE) & wc.WS_EX_TOPMOST
        assert gui.GetWindowText(h) == "Lanes input test" and gui.GetWindowText(root) == "Lanes input test"
        print("Restacked two windows on one hidden desktop without activation", flush=True)
        style = gui.GetWindowLong(root, wc.GWL_EXSTYLE)
        read = tool("get_window_state", **target, include_screenshot=True)
        assert read["structuredContent"]["lanes"] == dict(desktop=other, desktop_id=dest, current=False)
        refusal = call(driver, "tools/call", {"name":"run_steps","arguments":delayed}, check=False)
        assert refusal["isError"] and "one immediate action" in str(refusal["content"])
        result = tool("run_steps", **target, steps=[step], observe={})
        notes = [x.get("text", "") for x in result["content"] if x["type"] == "text"]
        assert "Lanes background window: guarded." in notes, str(notes)[:300]
        assert gui.GetWindowText(root) == "Canvas received" and gui.IsWindowEnabled(root)
        assert gui.GetWindowLong(root, wc.GWL_EXSTYLE) == style
        assert gui.GetForegroundWindow() != root and lanes("layout")["current_desktop"] == current
        print("Cua run_steps verified without WM_ACTIVATEAPP", flush=True)
        layer = cursor_layer(driver)
        expect_clip(layer, True)
        get_prop = ctypes.windll.user32.GetPropW
        assert get_prop(layer, "Lanes.AgentWindow") == root and get_prop(layer, "Lanes.AgentPid") == canvas.pid
        x, y = gui.GetWindowRect(root)[:2]
        before = gui.GetWindowRect(layer)[:2]
        for dx, dy in [(57, 28), (10, -5), (0, 0)]:
            gui.SetWindowPos(root, 0, x + dx, y + dy, 0, 0, wc.SWP_NOSIZE | wc.SWP_NOZORDER | wc.SWP_NOACTIVATE)
            for _ in range(60):
                if gui.GetWindowRect(layer)[:2] == (before[0]+dx, before[1]+dy):
                    break
                time.sleep(.025)
            assert gui.GetWindowRect(layer)[:2] == (before[0]+dx, before[1]+dy), (before, gui.GetWindowRect(layer))
            expect_clip(layer, True)
            if dx == 57:
                # The agent cannot reuse a click based on the old placement.
                stale = dict(target, session=session, steps=[step])
                refusal = call(driver, "tools/call", {"name":"run_steps","arguments":stale}, check=False)
                assert refusal["isError"] and "Window moved" in str(refusal["content"])
        print("Cursor followed the exact window through three position changes", flush=True)
        # Move only our own target. Without another cursor action it must
        # reappear on return and disappear on departure.
        lanes("move_window", **target, from_id=dest, to_id=desktops[current])
        expect_clip(layer, False)
        lanes("move_window", **target, from_id=desktops[current], to_id=dest)
        expect_clip(layer, True)
        assert gui.GetWindowText(root) == "Canvas received"
        assert gui.GetForegroundWindow() != root and lanes("layout")["current_desktop"] == current
        print("Cursor follows its window off desktop and back", flush=True)
        chromium = start(sys.executable, str(pathlib.Path(__file__).resolve()), "--fixture", "--chromium")
        frame = int(chromium.stdout.readline().split()[0])
        steps = [{"wait_for": {"text": "Example"}}, {"click": {"x": 260, "y": 156}}]
        current_batch = dict(pid=chromium.pid, window_id=frame, steps=steps, session=session)
        refusal = call(driver, "tools/call", {"name": "run_steps", "arguments": current_batch}, check=False)
        assert refusal["isError"] and "one immediate action" in str(refusal["content"])
        assert gui.GetWindowText(frame) == "Lanes input test"
        print("Rejected delayed Chromium input even on current desktop", flush=True)
        browser = {"pid": chromium.pid, "window_id": frame}
        lanes("move_window", **browser, from_id=desktops[current], to_id=dest)

        def observe_page():
            tree = tool("get_window_state", **browser, tree_format="elements",
                        include_screenshot=False)["structuredContent"]
            # A mismatched revision gives a distinct refusal only if a tree is
            # cached. This token can't trigger input on the disposable window.
            return dict(browser, session=session, ui_tree_revision=tree["ui_tree_revision"] + 1,
                        element_token=tree["snapshot_id"] + ":0")

        def click_error(args):
            response = call(driver, "tools/call", {"name":"click","arguments":args}, check=False)
            assert response["isError"]
            return str(response["content"])

        assert "stale_revision" in click_error(observe_page())
        stale = observe_page()
        other_session = session + "-screenshot"
        try:
            screenshot = dict(target, session=other_session, include_accessibility_tree=False, include_screenshot=True)
            call(driver, "tools/call", {"name":"get_window_state","arguments":screenshot})
            assert "stale_revision" in click_error(stale)
        finally:
            call(driver, "tools/call", {"name":"end_session","arguments":{"session":other_session}})
        stale = observe_page()
        assert gui.SendMessage(frame, wc.WM_APP + 4, 0, 0)
        assert "tab changed" in click_error(stale)
        stale = observe_page()
        tool("run_steps", **browser, steps=[{"wait_for": {"text": "missing-test-label", "gone": True}}], observe={})
        assert "own token from get_window_state" in click_error(stale)
        stale = observe_page()
        wrong_page = dict(browser, desktop_id=dest, label="Missing", document="https://example.net/")
        assert call(driver, "tools/call", {"name":"lanes_invoke","arguments":wrong_page}, check=False)["isError"]
        assert "own token from get_window_state" in click_error(stale)
        print("Dropped stale page snapshots after observations and native calls", flush=True)

        stale = observe_page()
        other_session = session + "-batch"
        try:
            read = dict(target, session=other_session, steps=[{"wait_for": {"text": "missing-test-label", "gone": True}}])
            call(driver, "tools/call", {"name":"run_steps","arguments":read})
            # Bring only the disposable frame back. The user stays put.
            lanes("move_window", **browser, from_id=dest, to_id=desktops[current])
            assert "Window moved" in click_error(stale)
            local = observe_page()
            assert "on the current desktop" in click_error(dict(local, session=other_session))
            assert "on the current desktop" not in click_error(observe_page())
            assert gui.GetWindowText(frame) == "Lanes input test"
            print("Required a fresh local Chromium token in the same session", flush=True)
        finally:
            call(driver, "tools/call", {"name":"end_session","arguments":{"session":other_session}})
        assert screen["background_apps"] == ["test"]
        program = pathlib.Path(json.loads(config.read_text())["test"]["path"])
        mutex = win32event.CreateMutex(None, True, "Local\\Lanes.Launch." + program.stem.upper())
        try:
            busy = call(driver, "tools/call", {"name":"lanes_launch","arguments":{"app":"test","to_id":dest}}, check=False)
            assert busy["isError"] and "in progress" in str(busy["content"])
        finally:
            win32event.ReleaseMutex(mutex)
            mutex.Close()
        opened = lanes("launch", app="test", to_id=dest)
        handle = opened["window_id"]
        try:
            assert gui.GetWindowText(handle) == "Hidden launch test"
            assert opened["desktop"] == other and gui.IsWindowVisible(handle) and not gui.IsIconic(handle)
            assert opened["front_on_desktop"] and in_front(handle)
            assert lanes("layout")["current_desktop"] == current
            for invalid in [{"app":"test","to_id":dest},{"app":"missing","to_id":dest}]:
                assert call(driver, "tools/call", {"name":"lanes_launch","arguments":invalid}, check=False)["isError"]
            print("New window on another desktop, no activation or duplicate launch", flush=True)
            page = dict(pid=opened["pid"], window_id=handle, desktop_id=dest, label="Run")
            internal = dict(page, document="chrome://new-tab-page/", label="Customize this page")
            refused = call(driver, "tools/call", {"name":"lanes_invoke","arguments":internal}, check=False)
            assert refused["isError"] and refused["structuredContent"]["sent"] is False
            assert refused["structuredContent"]["automatic_foreground_retry"] is False
            assert gui.GetWindowText(handle) == "Hidden launch test"
            wrong = dict(page, document="https://example.org/other")
            assert call(driver, "tools/call", {"name":"lanes_invoke","arguments":wrong}, check=False)["isError"]
            nested = dict(page, document="https://example.org/", label="Contact")
            refused = call(driver, "tools/call", {"name":"lanes_invoke","arguments":nested}, check=False)
            assert refused["isError"] and "No matching link" in str(refused["content"])
            assert gui.GetWindowText(handle) == "Hidden launch test"
            ambiguous = dict(page, document="https://example.org/", label="Duplicate")
            reply = call(driver, "tools/call", {"name":"lanes_invoke","arguments":ambiguous}, check=False)
            assert reply["isError"] and "More than one matching control" in str(reply["content"])
            assert gui.GetWindowText(handle) == "Hidden launch test"
            assert lanes("invoke", **page, document="https://example.org/")["delivery"] == "msaa"
            assert gui.GetWindowText(handle) == "Page action received" and gui.IsWindowEnabled(handle)
            assert lanes("layout")["current_desktop"] == current
            print("One native accessibility action on the matching document", flush=True)
            page["label"] = "Switch"
            assert lanes("invoke", **page, document="https://example.org/")["delivery"] == "msaa"
            assert gui.GetWindowText(handle) == "Toggle received" and gui.IsWindowEnabled(handle)
            assert gui.GetForegroundWindow() != handle and lanes("layout")["current_desktop"] == current
            print("One toggle on the matching document without activation", flush=True)
        finally:
            if gui.IsWindow(handle):
                gui.PostMessage(handle, wc.WM_CLOSE, 0, 0)
            for _ in range(40):
                if not gui.IsWindow(handle):
                    break
                time.sleep(.05)
    finally:
        for process in [chromium, canvas, child]:
            if process:
                process.stdin.close()
                process.wait(5)
        try:
            tool("end_session")
        finally:
            driver.stdin.close()
            driver.wait(5)


if __name__ == "__main__":
    if sys.argv[1] == "--fixture":
        fixture()
    else:
        run(str(pathlib.Path(sys.argv[1]).resolve()))
