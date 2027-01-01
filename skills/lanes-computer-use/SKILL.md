---
name: lanes-computer-use
description: Use Computer Use on a Windows PC running Lanes. Work on another virtual desktop, follow a window the user moved, and bring them to it only for a human step. Use for Windows app and browser control through the Lanes MCP adapter.
---

# Lanes Computer Use

Start with `lanes_layout`. Use the Lanes connection for the entire job. A separate desktop shares the user's mouse, keyboard and focus.

- **Choose a window.** Match the app, PID and window ID. Use the live rows and desktop IDs. Leave the user's active window and tabs alone. For a new window prefer an empty neighboring desktop. Use `lanes_launch` for a registered app. For an authorized separate launch, compare the map before and after and move only the new window with `lanes_move_window`. Verify `front_on_desktop` on its destination.
- **Work there.** Read the exact window. Send one immediate background action and verify the effect before repeating. Use `lanes_invoke` for a unique Chromium page control or a fresh page token from a complete, unfiltered `get_window_state` with `tree_format: "elements"` and `full_output: true`. For native controls use `lanes_controls` and `lanes_control`. A refusal never authorizes switching tools to take focus.
- **Follow a move.** Find the same PID and window ID again. Discard old coordinates and tokens. Read its new state and continue there. If the user took over, pause input. Never move it back on your own.

## When the user needs to act

For a human step such as signing in, stop input and check the window's current desktop. In T3 Code, get the current thread's title and pin state with `t3_thread_list`. Immediately before drawing attention, pin this thread with `t3_thread_organize` and verify the pin. Skip pinning if already pinned. This applies to any authorized visible control too.

Call `lanes_request_attention` once with the exact window, desktop ID, thread title and one short instruction in the user's language. Keep secrets out of both lines. If unavailable, give the location in chat and leave focus alone. Wait for the user. On completion, cancellation or failure, remove only the pin you added. Read the window again before resuming.
