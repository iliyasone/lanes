using System.Text.Json.Nodes;

namespace Lanes.Core;

public sealed record AgentFrame(int X, int Y, int W, int H);
public sealed class BackgroundRefusal(string message) : InvalidOperationException(message);

public sealed record AgentElement(string Document, string Label, string? Link, AgentFrame? Frame = null)
{
    // Browser-owned pages can focus a different native window (e.g. the New
    // Tab page opens a browser side panel) even through an accessibility call.
    // Match protocols, never a translated button caption or one special URL.
    public static bool Web(string value) => Uri.TryCreate(value, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && url.Host.Length != 0;

    public const string Refusal = "No input sent. Browser pages and links outside HTTP(S) can take focus. " +
        "Leave them read-only in the background. Do not retry with another input method.";

    public void CheckBackground()
    {
        if (!Web(Document) || Link != null && !Web(Link)) throw new BackgroundRefusal(Refusal);
    }

    // Rows can reorder. Bounds can veto a moved control, never distinguish
    // between two actions with the same name and destination.
    public AgentElement ForLookup() => this with { Frame = null };
}

// Retain only the information needed to re-identify a control. Input contents,
// screenshots, page source and password fields never enter this table.
public sealed class AgentSnapshot
{
    readonly Dictionary<string, AgentElement> _click = new();
    readonly HashSet<string> _edit = new();
    readonly HashSet<string> _blocked = new();
    readonly long _created = Environment.TickCount64;
    readonly ulong? _revision;
    AgentSnapshot(ulong? revision) => _revision = revision;
    public bool Expired => Environment.TickCount64 - _created > 90_000;

    public static AgentSnapshot Read(JsonObject state, bool filtered = false)
    {
        var snapshot = new AgentSnapshot((ulong?)state["ui_tree_revision"]);
        if (state["elements"] is not JsonArray elements || elements.Count > 5000) return snapshot;
        // A missing sibling cannot prove a unique action. The driver's query
        // can project a complete underlying walk to only a few visible rows.
        if (filtered || (bool?)state["elements_complete"] != true || (bool?)state["truncated"] == true ||
            (int?)state["total_element_count"] is int total && total != elements.Count) return snapshot;
        var rows = elements.OfType<JsonObject>().ToDictionary(row => (int)row["element_index"]!);
        string? TopLevelDocument(JsonObject node)
        {
            string? url = null;
            for (int depth = 0; depth < 65; depth++)
            {
                // A link's child can inherit its action without carrying its URL.
                // Only the link itself can be addressed, with its destination.
                if (depth > 0 && (string?)node["role"] == "Hyperlink") return null;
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
        // Count identities independently of click eligibility. A disabled
        // sibling can become enabled and take the position of a deleted row.
        var seen = new Dictionary<AgentElement, string?>();
        foreach (var (i, row) in rows)
        {
            if (TopLevelDocument(row) is not { } document) continue;
            string? token = (string?)row["element_token"];
            if (token != $"{state["snapshot_id"]}:{i}" || (bool?)row["enabled"] != true ||
                (bool?)row["is_password"] == true) token = null;
            string? role = (string?)row["role"];
            if (token != null && !AgentElement.Web(document))
            {
                snapshot._blocked.Add(token);
                continue;
            }
            if (role == "Edit" && token != null) { snapshot._edit.Add(token); continue; }
            if (role is not ("Button" or "Text" or "Hyperlink") ||
                (string?)row["label"] is not { Length: > 0 } label) continue;
            string? link = role == "Hyperlink" ? (string?)row["value"] : null;
            if (role == "Hyperlink" && string.IsNullOrEmpty(link)) continue;
            var identity = new AgentElement(document, label, link);
            if (!seen.TryAdd(identity, token))
            {
                if (seen[identity] is { } first) snapshot._click.Remove(first);
                continue;
            }
            if (token == null || row["frame"] is not JsonObject f) continue;
            var frame = new AgentFrame((int)f["x"]!, (int)f["y"]!, (int)f["w"]!, (int)f["h"]!);
            if (frame.W > 0 && frame.H > 0) snapshot._click[token] = identity with { Frame = frame };
        }
        return snapshot;
    }

    // A null result means the original driver may send a strict background
    // value change or scroll. Unbound mouse input is never a fallback.
    public static AgentElement? Resolve(string name, JsonObject args, AgentSnapshot? snapshot)
    {
        const string Hint = "Use the control's own token from get_window_state (complete unfiltered elements, full_output: true), or lanes_invoke. " +
            "Off-desktop Chromium mouse input, browser chrome and keyboard shortcuts can activate the window.";
        if (name == "run_steps") (name, args) = AgentInput.SingleStep(args);
        if (name is "scroll" or "move_cursor") return null;
        if (snapshot == null || snapshot.Expired || (string?)args["element_token"] is not { } token)
            throw new InvalidOperationException(Hint);
        if (args["ui_tree_revision"] != null && (ulong)args["ui_tree_revision"]! != snapshot._revision)
            throw new InvalidOperationException("stale_revision. Refresh get_window_state.");
        if (snapshot._blocked.Contains(token)) throw new BackgroundRefusal(AgentElement.Refusal);
        if (name == "set_value" && snapshot._edit.Contains(token)) return null;
        if (name == "click" && (string?)args["button"] is null or "left" && (int?)args["count"] is null or 1 &&
            args["action"] == null && args["modifier"] == null && args["x"] == null && args["y"] == null &&
            snapshot._click.TryGetValue(token, out var element))
        {
            element.CheckBackground();
            return element;
        }
        throw new InvalidOperationException(Hint);
    }
}
