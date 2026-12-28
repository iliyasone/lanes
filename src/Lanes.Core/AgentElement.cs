using System.Text.Json.Nodes;

namespace Lanes.Core;

public sealed record AgentFrame(int X, int Y, int W, int H);
public sealed record AgentElement(string Document, string Label, string? Link, AgentFrame? Frame = null);

// Retain only the information needed to re-identify a control. Input contents,
// screenshots, page source and password fields never enter this table.
public sealed class AgentSnapshot
{
    readonly Dictionary<string, AgentElement> _click = new();
    readonly HashSet<string> _edit = new();
    readonly long _created = Environment.TickCount64;
    readonly ulong? _revision;
    AgentSnapshot(ulong? revision) => _revision = revision;
    public bool Expired => Environment.TickCount64 - _created > 90_000;

    public static AgentSnapshot Read(JsonObject state)
    {
        var snapshot = new AgentSnapshot((ulong?)state["ui_tree_revision"]);
        if (state["elements"] is not JsonArray elements || elements.Count > 5000) return snapshot;
        var rows = elements.OfType<JsonObject>().ToDictionary(row => (int)row["element_index"]!);
        var children = rows.Values.Where(e => e["parent_index"] != null).ToLookup(e => (int)e["parent_index"]!);
        string? TopLevelDocument(JsonObject node)
        {
            string? url = null;
            for (int depth = 0; depth < 65; depth++)
            {
                if ((string?)node["role"] == "Document")
                {
                    // The renderer lookup addresses the outer document only.
                    // Even a same-URL frame has a separate control tree.
                    if (url != null || (string?)node["value"] is not { Length: > 0 } value) return null;
                    url = value;
                }
                if ((int?)node["parent_index"] is not int parent) return url;
                if (!rows.TryGetValue(parent, out var up)) return null;
                node = up;
            }
            return null;
        }
        foreach (var (i, row) in rows)
        {
            string? token = (string?)row["element_token"];
            if (token == null || token != $"{state["snapshot_id"]}:{i}" || (bool?)row["enabled"] != true ||
                (bool?)row["is_password"] == true) continue;
            if (TopLevelDocument(row) is not { } document) continue;
            string? role = (string?)row["role"];
            if (role == "Edit") { snapshot._edit.Add(token); continue; }
            var item = row;
            if (role == "Group" && children[i].Count() == 1) item = children[i].First();
            if ((string?)item["role"] is not ("Button" or "Text" or "Hyperlink") ||
                (string?)item["label"] is not { Length: > 0 } label || item["frame"] is not JsonObject f) continue;
            string? link = (string?)item["role"] == "Hyperlink" ? (string?)item["value"] : null;
            if ((string?)item["role"] == "Hyperlink" && string.IsNullOrEmpty(link)) continue;
            var frame = new AgentFrame((int)f["x"]!, (int)f["y"]!, (int)f["w"]!, (int)f["h"]!);
            if (frame.W > 0 && frame.H > 0) snapshot._click[token] = new(document, label, link, frame);
        }
        return snapshot;
    }

    // A delayed batch can outlive a swipe even if it starts on the current
    // desktop. Check every Chromium write in its own MCP call.
    public static (string Name, JsonObject Args) SingleStep(JsonObject args)
    {
        if (args["steps"] is JsonArray { Count: 1 } steps && steps[0] is JsonObject step &&
            step["wait_for"] == null && step["expect"] == null)
        {
            string name = (string?)step["tool"] ?? step.First(p => p.Key != "timeout_ms").Key;
            var action = step["args"] as JsonObject ?? step[name] as JsonObject ?? step;
            // Cua polls a role/name selector for up to three seconds by default.
            if (action["role"] == null && action["name"] == null && action["nth"] == null)
                return (name, action);
        }
        throw new InvalidOperationException("Send one immediate Chromium action per call. Observe separately.");
    }

    // A null result means the original driver may send a strict background
    // value change or scroll. Unbound mouse input is never a fallback.
    public static AgentElement? Resolve(string name, JsonObject args, AgentSnapshot? snapshot)
    {
        const string Hint = "Use one page control from get_window_state (tree_format: elements), or lanes_invoke. " +
            "Off-desktop Chromium mouse input, browser chrome and keyboard shortcuts can activate the window.";
        if (name == "run_steps") (name, args) = SingleStep(args);
        if (name is "scroll" or "move_cursor") return null;
        if (snapshot == null || snapshot.Expired || (string?)args["element_token"] is not { } token)
            throw new InvalidOperationException(Hint);
        if (args["ui_tree_revision"] != null && (ulong)args["ui_tree_revision"]! != snapshot._revision)
            throw new InvalidOperationException("stale_revision. Refresh get_window_state.");
        if (name == "set_value" && snapshot._edit.Contains(token)) return null;
        if (name == "click" && (string?)args["button"] is null or "left" && (int?)args["count"] is null or 1 &&
            args["action"] == null && args["modifier"] == null && args["x"] == null && args["y"] == null &&
            snapshot._click.TryGetValue(token, out var element)) return element;
        throw new InvalidOperationException(Hint);
    }
}
