---
name: lanes-computer-use
description: Use Computer Use on a Windows PC running Lanes. Work on another virtual desktop, follow a window the user moved, and bring them to it only for a human step. Use for Windows app and browser control through the Lanes MCP adapter.
---

# Lanes Computer Use

Start with `lanes_layout`. Use the Lanes connection for the entire job. A separate desktop shares the user's mouse, keyboard and focus.

- **Choose a window.** Match the app, PID and window ID on the live map. Leave the user's active window and tabs alone.
- **Open in front on another desktop.** Prefer `empty_desktop_id`. Use `lanes_launch` for a registered app. For an authorized separate launch, compare the map before and after and move only the new window with `lanes_move_window`. Check `front_on_desktop`. If covered there, use the same desktop ID for both ends of the move and check again. Never take focus to uncover it.
- **Work there.** Read the exact window. Send one immediate background action and verify its effect. For HTTP(S) pages use `lanes_invoke` or one fresh page token from a complete, unfiltered `get_window_state` with `tree_format: "elements"` and `full_output: true`. Leave browser settings and New Tab read-only. For native controls use `lanes_controls` and `lanes_control`.
- **Keep focus with the user.** If the action could take focus, stop before input. Never bypass a refusal. After a timeout or `foreground_changed`, the action may already have succeeded. Stop and read the window again. Never repeat it automatically.
- **Follow a move.** Find the same PID and window ID again. Discard old coordinates and tokens. Read its new state and continue there. If the user took over, pause input. Never move it back on your own.

## When the user needs to act

For a human step such as signing in, stop input and check the window's current desktop. In T3 Code find `currentThreadId` in `t3_thread_list`. Immediately before drawing attention, call `t3_thread_organize(action: "pin")` yourself and verify the pin. Skip this if already pinned. Do this before any authorized foreground action too.

Call `lanes_request_attention` once with the exact window, desktop ID and a short `reason` in the user's language. If offered, pass the current thread's bare `t3-thread://` URL as `lanes_thread`. Otherwise pass `thread_title`. Keep secrets out of both lines. If unavailable, give the location in the pinned chat and leave focus alone. Wait for the user. Once answered or cancelled, unpin only if you added the pin. Read the window again before resuming.
