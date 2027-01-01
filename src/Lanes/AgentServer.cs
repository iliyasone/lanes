using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Lanes.Core;

namespace Lanes;

sealed class DeliveryUncertain(string status, Exception? inner = null) : InvalidOperationException(
    $"Window status {status}. Input may already have reached the app. Do not repeat it. Read the window again.", inner)
{
    public string Status => status;
}

// MCP stdio. Only an explicit attention request talks to the Lanes tray.
static class AgentServer
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    static JsonObject Tool(string name, string description, object properties, string[] required, bool readOnly = false) =>
        JsonSerializer.SerializeToNode(new
        {
            name, description, inputSchema = new { type = "object", properties, required, additionalProperties = false },
            annotations = new { readOnlyHint = readOnly, destructiveHint = !readOnly && name != "lanes_move_window",
                openWorldHint = name is "lanes_invoke" or "lanes_control" or "lanes_launch" }
        })!.AsObject();

    internal static IEnumerable<JsonObject> Tools()
    {
        yield return Tool("lanes_layout",
            "Look here first for Windows desktop requests. Rows are top to bottom, cells left to right. " +
            "offset 0 aligns with the current desktop. Use left/right/up/down for actual swipe destinations. " +
            "Prefer empty_desktop_id for new windows. front_on_desktop marks the first non-minimized app on each " +
            "desktop even with an app filter. Follow the same PID and window ID if moved. Titles are opt-in.",
            new { app = new { type = "string", description = "Optional process name filter" },
                include_titles = new { type = "boolean", @default = false } }, [], true);
        var number = new { type = "integer", minimum = 1 };
        var id = new { type = "string", format = "uuid" };
        var text = new { type = "string", minLength = 1 };
        var handoff = Tool("lanes_request_attention",
            "Only for a step the user must do in this window. Stop input. In T3 Code pin the calling thread with " +
            "t3_thread_organize and verify with t3_thread_list first. Switches once with Lanes and shows the " +
            "thread title and one short instruction. Wait for the user. Remove only your temporary pin afterwards.",
            new { window_id = number, pid = number, desktop_id = id,
                thread_title = new { type = "string", minLength = 1, maxLength = 200 },
                reason = new { type = "string", minLength = 1, maxLength = 120, description = "One human step in the user's language. No secrets." } },
            ["window_id", "pid", "desktop_id", "thread_title", "reason"]);
        if (ThreadPin.Required)
        {
            var schema = handoff["inputSchema"]!;
            var props = schema["properties"]!.AsObject();
            props.Remove("thread_title");
            props[ThreadPin.Link] = JsonSerializer.SerializeToNode(ThreadPin.Schema);
            schema["required"] = new JsonArray("window_id", "pid", "desktop_id", ThreadPin.Link, "reason");
        }
        yield return handoff;
        yield return Tool("lanes_launch",
            "Start a locally registered Win32 app on another desktop. Select its name from background_apps in " +
            "lanes_layout. Prefer empty_desktop_id. Check front_on_desktop. Does not duplicate a running app.",
            new { app = text, to_id = id }, ["app", "to_id"]);
        yield return Tool("lanes_invoke",
            "Invoke an HTTP(S) page control on another desktop. Browser-internal pages are read-only. Use the exact Document " +
            "value and button, switch or hyperlink label from get_window_state. For links supply the exact link value. " +
            "Works below the fold. Never uses the address bar, real pointer, extension or browser debugging.",
            new { window_id = number, pid = number, desktop_id = id, document = text, label = text, link = text },
            ["window_id", "pid", "desktop_id", "document", "label"]);
        yield return Tool("lanes_move_window",
            "Move one authorized background window without switching desktops. Use both GUIDs from a fresh lanes_layout. " +
            "On a hidden destination put it in front without activating it. Use the same ID twice to uncover a new " +
            "window already there. Verify front_on_desktop. Follow the user's moves without undoing them.",
            new { window_id = number, pid = number, from_id = id, to_id = id },
            ["window_id", "pid", "from_id", "to_id"]);
        yield return Tool("lanes_controls",
            "List ordinary Win32 push buttons and writable text fields in an off-desktop window, even if " +
            "its accessibility tree omits them. Returns button captions and positions, never field contents.",
            new { window_id = number, pid = number, desktop_id = id }, ["window_id", "pid", "desktop_id"], true);
        yield return Tool("lanes_control",
            "Act once on a control from lanes_controls without activating the window. Supply value only " +
            "for set_value. Verify the effect before any retry.",
            new { window_id = number, pid = number, desktop_id = id, control_id = number,
                action = new { type = "string", @enum = new[] { "click", "set_value" } },
                value = new { type = "string", maxLength = 16384 } },
            ["window_id", "pid", "desktop_id", "control_id", "action"]);
    }

    internal static JsonObject Result(object value, bool error = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = JsonSerializer.Serialize(value, Json) }),
        ["structuredContent"] = JsonSerializer.SerializeToNode(value, Json),
        ["isError"] = error
    };

    internal static JsonObject Failure(Exception e) => e switch
    {
        BackgroundRefusal => Result(new { error = e.Message, sent = false, automatic_foreground_retry = false }, true),
        DeliveryUncertain uncertain => Result(new { error = e.Message, status = uncertain.Status,
            delivery = "unknown", automatic_foreground_retry = false }, true),
        _ => Result(new { error = e.Message, automatic_foreground_retry = false }, true)
    };

    internal static JsonObject Call(string name, JsonObject args)
    {
        try
        {
            return Result(name switch
            {
                "lanes_layout" => AgentDesktops.Layout(args["include_titles"]?.GetValue<bool>() ?? false, (string?)args["app"]),
                "lanes_request_attention" => new AttentionTarget((IntPtr)(long)args["window_id"]!, (uint)args["pid"]!,
                    Guid.Parse((string)args["desktop_id"]!)).Show(AgentAttention.Create(ThreadPin.Title(args), (string?)args["reason"])),
                "lanes_launch" => AgentLaunch.Start((string)args["app"]!, Guid.Parse((string)args["to_id"]!)),
                "lanes_invoke" => AgentPage.Invoke(new AgentTarget((uint)args["pid"]!, (long)args["window_id"]!),
                    Guid.Parse((string)args["desktop_id"]!),
                    new AgentElement((string)args["document"]!, (string)args["label"]!, (string?)args["link"])),
                "lanes_move_window" => AgentDesktops.Move((IntPtr)(long)args["window_id"]!, (uint)args["pid"]!,
                    Guid.Parse((string)args["from_id"]!), Guid.Parse((string)args["to_id"]!)),
                "lanes_controls" => AgentControls.List((IntPtr)(long)args["window_id"]!, (uint)args["pid"]!,
                    Guid.Parse((string)args["desktop_id"]!)),
                "lanes_control" => AgentControls.Act((IntPtr)(long)args["window_id"]!, (uint)args["pid"]!,
                    Guid.Parse((string)args["desktop_id"]!), (IntPtr)(long)args["control_id"]!,
                    (string)args["action"]!, (string?)args["value"]),
                _ => throw new ArgumentException("Unknown Lanes tool.")
            });
        }
        catch (Exception e) { return Failure(e); }
    }

    internal static JsonObject? Reply(JsonObject request)
    {
        string? method = (string?)request["method"];
        if (!request.ContainsKey("id") || method == null) return null;
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone() };
        var parameters = request["params"] as JsonObject ?? new();
        switch (method)
        {
            case "initialize":
                string? requested = (string?)parameters["protocolVersion"];
                reply["result"] = new JsonObject
                {
                    ["protocolVersion"] = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"
                        ? requested : "2025-11-25",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "lanes", ["version"] = Program.Version }
                };
                break;
            case "ping": reply["result"] = new JsonObject(); break;
            case "tools/list": reply["result"] = new JsonObject { ["tools"] = new JsonArray(Tools().ToArray()) }; break;
            case "tools/call":
                reply["result"] = Call((string?)parameters["name"] ?? "", parameters["arguments"] as JsonObject ?? new());
                break;
            default: reply["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found." }; break;
        }
        return reply;
    }

    public static int Run(bool withCua = false, bool grantProfile = false)
    {
        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        using var driver = withCua ? new CuaServer(output, grantProfile) : null;
        while (input.ReadLine() is { } line)
        {
            JsonObject? request = null;
            try
            {
                request = JsonNode.Parse(line)!.AsObject();
                var reply = driver == null ? Reply(request) : driver.Route(request);
                if (reply != null) output.WriteLine(reply.ToJsonString());
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException or
                FormatException or InvalidCastException or OverflowException)
            {
                if (request != null && request["id"] == null) continue;
                var error = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request?["id"]?.DeepClone(),
                    ["error"] = new JsonObject { ["code"] = request == null ? -32700 : -32602,
                        ["message"] = "Invalid MCP request." } };
                output.WriteLine(error.ToJsonString());
            }
        }
        return 0;
    }
}
