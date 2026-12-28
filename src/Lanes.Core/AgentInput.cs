using System.Text.Json.Nodes;

namespace Lanes.Core;

// Resolve the complete batch before its first input. Pin inherited targets on each
// step: Cua can otherwise infer a different window from a token or a previous check.
public readonly record struct AgentTarget(uint Pid, long Window);
public sealed record AgentInput(AgentTarget? Target, bool Foreground, bool HasWrites, string? Error = null)
{
    public const string Consent = "lanes_allow_focus";
    const string Missing = "Specify pid and window_id from lanes_layout on each background action.";
    const string Visible = "This action may interrupt the user. Use a targeted background action. " +
        "Visible control requires explicit user permission for this call.";

    static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
    {
        "click", "double_click", "right_click", "scroll", "drag", "move_cursor",
        "hotkey", "press_key", "type_text", "set_value", "invoke_menu"
    };

    public static bool NeedsPolicy(string tool) => Actions.Contains(tool) || tool is
        "run_steps" or "bring_to_front" or "run_script" or "replay_trajectory" or "launch_app" or
        "browser_prepare" or "browser_click" or "browser_pointer" or "browser_dialog" or "set_window_frame";

    static bool Foregrounds(JsonObject args) =>
        string.Equals(Text(args, "delivery_mode"), "foreground", StringComparison.OrdinalIgnoreCase);

    static bool Paced(string tool, JsonObject args) =>
        tool == "drag" || tool == "type_text" && (int?)args["delay_ms"] > 0;

    // A swipe can release the guard while Cua is waiting between steps or
    // resolving a role/name selector (up to three seconds by default).
    public static (string Name, JsonObject Args) SingleStep(JsonObject args)
    {
        if (args["steps"] is JsonArray { Count: 1 } steps && steps[0] is JsonObject step &&
            step["wait_for"] == null && step["expect"] == null)
        {
            string name = (string?)step["tool"] ?? step.First(p => p.Key != "timeout_ms").Key;
            var action = step["args"] as JsonObject ?? step[name] as JsonObject ?? step;
            if (action["role"] == null && action["name"] == null && action["nth"] == null)
                return (name, action);
        }
        throw new InvalidOperationException("Send one immediate action per call. Observe separately.");
    }

    static string? Text(JsonObject? obj, string name) =>
        obj?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // A native action replaces the Cua batch, so prepare its follow-up read
    // before sending the action. Keep the driver's capture options and defaults.
    public static JsonObject? Observation(JsonObject args, AgentTarget target)
    {
        if (args["observe"] == null) return null;
        if (args["observe"] is not JsonObject observe ||
            observe["pid"] != null && (uint)observe["pid"]! != target.Pid ||
            observe["window_id"] != null && (long)observe["window_id"]! != target.Window ||
            observe["session"] != null && !JsonNode.DeepEquals(observe["session"], args["session"]) ||
            observe["app"] != null || observe["window"] != null || observe["target"] != null)
            throw new InvalidOperationException("Observe the same window and session, or send a separate read.");
        var read = observe.DeepClone().AsObject();
        read["pid"] = target.Pid;
        read["window_id"] = target.Window;
        if (args["session"] != null) read["session"] = args["session"]!.DeepClone();
        read["include_screenshot"] ??= false;
        read["max_elements"] ??= 250;
        if (!read.ContainsKey("since")) read["since"] = "latest";
        return read;
    }

    static AgentTarget? TargetOf(JsonObject a, AgentTarget? parent)
    {
        var nested = a["target"] as JsonObject;
        if (a["scope"] != null && Text(a, "scope") != "window") return null;
        if (a["target"] != null && Text(nested, "kind") != "window") return null;
        if (a["app"] != null || a["window"] != null) return null;
        var pid = nested?["pid"] ?? a["pid"];
        var hwnd = nested?["window_id"] ?? a["window_id"];
        if (nested != null && (a["pid"] != null || a["window_id"] != null)) return null;
        if (pid == null && hwnd == null && nested == null) return parent;
        if (pid is not JsonValue p || hwnd is not JsonValue h ||
            !p.TryGetValue<uint>(out var id) || !h.TryGetValue<long>(out var window) || id == 0 || window <= 0)
            return null;
        return new(id, window);
    }

    // Mutate only this call's arguments. The permission is never retained or
    // forwarded to Cua. Explicit background disables even the driver's opt-in
    // "brief foreground" setting. Never escalate a refused action ourselves.
    public static AgentInput Plan(string tool, JsonObject args)
    {
        AgentInput Refuse(string error) => new(null, false, true, error);
        if (!NeedsPolicy(tool)) return new(null, false, false);
        bool allowed = args[Consent] is JsonValue v && v.TryGetValue<bool>(out var yes) && yes;
        args.Remove(Consent);
        if (args["foreground_fallback"]?.GetValue<bool>() == true)
            return Refuse("Automatic foreground fallback is off. Use background actions.");
        if (Foregrounds(args) || tool is "bring_to_front" or "run_script" or "replay_trajectory"
            || tool == "browser_prepare" && args["allow_launch"]?.GetValue<bool>() == true)
            return allowed ? new(null, true, true) : Refuse(Visible);
        if (tool == "launch_app")
        {
            if (allowed) return new(null, true, true);
            // Even a minimized launch can delegate to a running instance
            // (e.g. the user's browser) which may then activate itself.
            return Refuse("Use lanes_launch for a registered app or select an existing window from lanes_layout. " + Visible);
        }
        if (tool != "move_cursor" && tool != "set_window_frame") args["delivery_mode"] = "background";
        // Browser targets have their own, non-HWND addressing scheme.
        if (tool.StartsWith("browser_", StringComparison.Ordinal)) return new(null, false, true);
        const string Timed = "Dragging and paced typing can outlast a desktop change. Use an immediate action.";
        if (Paced(tool, args)) return Refuse(Timed);
        var outer = TargetOf(args, null);
        if (tool != "run_steps")
            return outer == null ? Refuse(Missing) : new(outer, false, true);
        if (args["app"] != null || args["window"] != null || args["target"] != null) return Refuse(Missing);
        if (args["steps"] is not JsonArray steps) return Refuse("Missing steps.");
        foreach (var entry in steps)
        {
            if (entry is not JsonObject step) return Refuse("Invalid step.");
            string? name = Text(step, "tool");
            bool shorthand = name == null;
            if (shorthand)
            {
                var keys = step.Select(p => p.Key).Where(k => k is not ("wait_for" or "expect" or "timeout_ms")).ToList();
                if (keys.Count == 0 && (step["wait_for"] != null || step["expect"] != null)) continue;
                if (keys.Count != 1) return Refuse("One action per step.");
                name = keys[0];
            }
            if (name is "get_window_state" or "get_accessibility_tree" or "list_windows" or "verify_state" or "zoom") continue;
            if (name == null || !Actions.Contains(name)) return Refuse("Unknown background step.");
            var a = shorthand ? step[name] as JsonObject : step["args"] as JsonObject ?? step;
            if (a == null) return Refuse("Invalid step arguments.");
            if (Paced(name, a)) return Refuse(Timed);
            if (Foregrounds(a) || Foregrounds(step) || a.ContainsKey(Consent))
                return Refuse("Cannot mix background and foreground actions.");
            // Even a window on the active desktop can be left behind during
            // an in-batch delay. Only read-only checks may be batched.
            try { SingleStep(args); }
            catch (InvalidOperationException e) { return Refuse(e.Message); }
            var actual = TargetOf(a, outer);
            if (actual == null) return Refuse(Missing);
            if (name != "move_cursor") a["delivery_mode"] = "background";
            if (a["target"] == null)
            {
                a["pid"] = actual.Value.Pid;
                a["window_id"] = actual.Value.Window;
            }
            return new(actual, false, true);
        }
        return new(null, false, false);
    }
}
