using Lanes.Core;
using System.Text.Json.Nodes;
using Xunit;

public class AgentInputTests
{
    static AgentInput Plan(string tool, string json) => AgentInput.Plan(tool, JsonNode.Parse(json)!.AsObject());

    [Theory]
    [InlineData("click", """{"pid":42,"window_id":23,"element_token":"s:3"}""")]
    [InlineData("set_value", """{"target":{"kind":"window","pid":42,"window_id":23}}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"click","args":{"element_token":"s:4"}}]}""")]
    [InlineData("run_steps", """{"steps":[{"tool":"click","pid":42,"window_id":23}]}""")]
    public void OneExplicitTargetPerAction(string tool, string json)
    {
        var actual = Plan(tool, json);
        Assert.Null(actual.Error);
        Assert.Equal(new AgentTarget(42, 23), actual.Target);
        Assert.True(actual.HasWrites);
        Assert.False(actual.Foreground);
    }

    [Theory]
    [InlineData("click", """{"scope":"desktop"}""")]
    [InlineData("click", """{"window_id":23}""")]
    [InlineData("click", """{"pid":42,"window_id":23,"target":{"pid":3,"window_id":5}}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"click"},{"tool":"click","args":{"pid":42,"window_id":24}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"click"},{"tool":"click"}],"delay_ms":1000}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"type_text":{"text":"test","delay_ms":200}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"drag","args":{"duration_ms":10000}}]}""")]
    [InlineData("drag", """{"pid":42,"window_id":23}""")]
    [InlineData("type_text", """{"pid":42,"window_id":23,"text":"test","delay_ms":200}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"wait_for":{"text":"done"}},{"click":{"x":5,"y":8}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"click":{"delivery_mode":"foreground"}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"click":{"app":"Other"}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"foreground_fallback":true,"steps":[{"tool":"click"}]}""")]
    public void RejectAmbiguousOrMixedBatchesBeforeClicking(string tool, string json)
        => Assert.NotNull(Plan(tool, json).Error);

    [Fact]
    public void ObservingAndDeliberateForegroundAreSeparate()
    {
        Assert.False(Plan("get_window_state", """{"pid":42,"window_id":23}""").HasWrites);
        Assert.NotNull(Plan("click", """{"delivery_mode":"foreground"}""").Error);
        Assert.True(Plan("click", """{"delivery_mode":"foreground","lanes_allow_focus":true}""").Foreground);
        Assert.False(Plan("run_steps", """{"steps":[{"wait_for":{"text":"done"}}]}""").HasWrites);
        Assert.False(Plan("run_steps", """{"steps":[{"expect":[{"text":"done"}]}]}""").HasWrites);
    }

    [Theory]
    [InlineData("click", """{"delivery_mode":"FOREGROUND","pid":42,"window_id":23}""")]
    [InlineData("click", """{"target":{"kind":"desktop","pid":42,"window_id":23}}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"wait_for":{},"tap":{"pid":77,"window_id":8}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"click","args":{"delivery_mode":"Foreground"}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"tool":"click","target":{"kind":"window"}}]}""")]
    [InlineData("run_steps", """{"pid":42,"window_id":23,"steps":[{"click":{},"set_value":{}}]}""")]
    [InlineData("bring_to_front", "{}")]
    [InlineData("run_script", "{}")]
    [InlineData("replay_trajectory", "{}")]
    [InlineData("browser_prepare", """{"allow_launch":true}""")]
    [InlineData("launch_app", """{"name":"Chrome"}""")]
    [InlineData("launch_app", """{"path":"editor.exe","start_minimized":false}""")]
    [InlineData("launch_app", """{"path":"chrome.exe","start_minimized":true}""")]
    [InlineData("launch_app", """{"urls":["https://example.org/"]}""")]
    public void ImplicitActivationIsRefused(string tool, string json) => Assert.NotNull(Plan(tool, json).Error);

    [Theory]
    [InlineData("""{"tool":"click","args":{"element_token":"s:1"}}""", "args")]
    [InlineData("""{"type_text":{"text":"sample"}}""", "type_text")]
    [InlineData("""{"tool":"press_key","key":"return"}""", "")]
    public void StrictBackgroundAndTargetFollowEveryStep(string action, string key)
    {
        var args = JsonNode.Parse("{\"pid\":42,\"window_id\":23,\"steps\":[" + action + "]}")!.AsObject();
        Assert.Null(AgentInput.Plan("run_steps", args).Error);
        Assert.Equal("background", (string?)args["delivery_mode"]);
        var step = args["steps"]![0]!;
        if (key != "") step = step[key]!;
        Assert.Equal(42u, (uint)step["pid"]!);
        Assert.Equal(23L, (long)step["window_id"]!);
        Assert.Equal("background", (string?)step["delivery_mode"]);
    }

    [Fact]
    public void ObservationIsBoundToTheActionAndKeepsCaptureOptions()
    {
        var args = JsonNode.Parse("""
            {"session":"a","observe":{"pid":42,"include_accessibility_tree":false,
             "include_screenshot":true,"max_dimension":560,"since":null}}
            """)!.AsObject();
        var read = AgentInput.Observation(args, new(42, 23))!;
        Assert.Equal(23L, (long)read["window_id"]!);
        Assert.Equal("a", (string?)read["session"]);
        Assert.True((bool)read["include_screenshot"]!);
        Assert.False((bool)read["include_accessibility_tree"]!);
        Assert.Equal(560, (int)read["max_dimension"]!);
        Assert.Null(read["since"]);
        Assert.Null(args["observe"]!["window_id"]);
    }

    [Theory]
    [InlineData("""{"observe":{"window_id":24}}""")]
    [InlineData("""{"observe":{"pid":41}}""")]
    [InlineData("""{"session":"a","observe":{"session":"b"}}""")]
    public void RefuseConflictingObservationBeforeSendingTheAction(string json) =>
        Assert.Throws<InvalidOperationException>(() =>
            AgentInput.Observation(JsonNode.Parse(json)!.AsObject(), new(42, 23)));

    [Fact]
    public void LaunchAndPermissionAreScopedToOneCall()
    {
        var args = JsonNode.Parse("""{"path":"editor.exe"}""")!.AsObject();
        Assert.NotNull(AgentInput.Plan("launch_app", args).Error);
        args[AgentInput.Consent] = true;
        Assert.True(AgentInput.Plan("launch_app", args).Foreground);
        Assert.NotNull(AgentInput.Plan("launch_app", args).Error);
        var visible = JsonNode.Parse("""{"lanes_allow_focus":true}""")!.AsObject();
        Assert.True(AgentInput.Plan("bring_to_front", visible).Foreground);
        Assert.False(visible.ContainsKey(AgentInput.Consent));
        Assert.NotNull(AgentInput.Plan("bring_to_front", visible).Error);
    }
}
