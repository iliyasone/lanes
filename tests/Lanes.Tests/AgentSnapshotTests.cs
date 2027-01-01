using System.Text.Json.Nodes;
using Lanes.Core;
using Xunit;

public class AgentSnapshotTests
{
    static AgentSnapshot Snapshot() => AgentSnapshot.Read(JsonNode.Parse("""
        {"snapshot_id":"s1","ui_tree_revision":17,"elements_complete":true,"elements":[
          {"element_index":1,"role":"Edit","label":"Address","enabled":true,"element_token":"s1:1"},
          {"element_index":2,"role":"Document","value":"https://example.org/"},
          {"element_index":3,"parent_index":2,"role":"Edit","enabled":true,"element_token":"s1:3"},
          {"element_index":4,"parent_index":2,"role":"Hyperlink","enabled":true,"label":"Buy","value":"https://example.org/item",
           "element_token":"s1:4","frame":{"x":1,"y":2,"w":10,"h":20}},
          {"element_index":5,"parent_index":2,"role":"Group","enabled":true,"element_token":"s1:5"},
          {"element_index":6,"parent_index":5,"role":"Text","enabled":true,"label":"Go","element_token":"s1:6",
           "frame":{"x":3,"y":4,"w":20,"h":15}},
          {"element_index":7,"parent_index":2,"role":"Edit","enabled":true,"is_password":true,"element_token":"s1:7"},
          {"element_index":8,"parent_index":2,"role":"Button","enabled":false,"label":"Disabled","element_token":"s1:8"},
          {"element_index":9,"parent_index":9,"role":"Edit","enabled":true,"element_token":"s1:9"},
          {"element_index":10,"parent_index":2,"role":"Document","value":"https://example.org/"},
          {"element_index":11,"parent_index":10,"role":"Hyperlink","enabled":true,"label":"Buy","value":"https://example.org/item",
           "element_token":"s1:11","frame":{"x":1,"y":2,"w":10,"h":20}},
          {"element_index":12,"parent_index":2,"role":"Document","value":"https://example.net/"},
          {"element_index":13,"parent_index":12,"role":"Edit","enabled":true,"element_token":"s1:13"}
        ]}
        """)!.AsObject());

    static AgentElement? Resolve(string tool, string args) =>
        AgentSnapshot.Resolve(tool, JsonNode.Parse(args)!.AsObject(), Snapshot());

    [Theory]
    [InlineData("chrome://new-tab-page/", null)]
    [InlineData("ChRoMe://settings/", null)]
    [InlineData("edge://newtab/", null)]
    [InlineData("about:blank", null)]
    [InlineData("chrome-extension://example/settings.html", null)]
    [InlineData("https://example.org/", "mailto:example@example.org")]
    [InlineData("https://example.org/", "custom-app://open")]
    [InlineData("file:///C:/test.html", null)]
    public void Browser_owned_actions_are_refused_before_lookup(string document, string? link)
    {
        var element = new AgentElement(document, "Customize this page", link);
        Assert.Throws<BackgroundRefusal>(element.CheckBackground);
    }

    [Fact]
    public void An_internal_page_cannot_be_activated_indirectly_with_tokens()
    {
        var state = AgentSnapshot.Read(JsonNode.Parse("""
            {"snapshot_id":"s","elements_complete":true,"elements":[
                {"element_index":0,"role":"Document","value":"chrome://new-tab-page/"},
                {"element_index":1,"parent_index":0,"role":"Button","enabled":true,"element_token":"s:1",
                    "label":"Customize this page","frame":{"x":1,"y":1,"w":40,"h":10}},
                {"element_index":2,"parent_index":0,"role":"Edit","enabled":true,"element_token":"s:2"}]}
            """)!.AsObject());
        Assert.Throws<BackgroundRefusal>(() => AgentSnapshot.Resolve("click", new JsonObject { ["element_token"] = "s:1" }, state));
        Assert.Throws<BackgroundRefusal>(() => AgentSnapshot.Resolve("set_value", new JsonObject { ["element_token"] = "s:2" }, state));
        Assert.Throws<BackgroundRefusal>(() => AgentSnapshot.Resolve("run_steps",
            JsonNode.Parse("""{"steps":[{"click":{"element_token":"s:1"}}]}""")!.AsObject(), state));
    }

    [Fact]
    public void Text_inside_a_link_cannot_bypass_the_destination_check()
    {
        var state = AgentSnapshot.Read(JsonNode.Parse("""
            {"snapshot_id":"s","elements_complete":true,"elements":[
                {"element_index":0,"role":"Document","value":"https://example.org/"},
                {"element_index":1,"parent_index":0,"role":"Hyperlink","enabled":true,"element_token":"s:1",
                    "label":"Contact","value":"mailto:hello@example.org","frame":{"x":1,"y":1,"w":40,"h":10}},
                {"element_index":2,"parent_index":1,"role":"Text","enabled":true,"element_token":"s:2",
                    "label":"Contact","frame":{"x":1,"y":1,"w":40,"h":10}}]}
            """)!.AsObject());
        Assert.Throws<BackgroundRefusal>(() => AgentSnapshot.Resolve("click", new JsonObject { ["element_token"] = "s:1" }, state));
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", new JsonObject { ["element_token"] = "s:2" }, state));
    }

    [Fact]
    public void NamedClicksRetainDocumentDestinationAndBounds()
    {
        Assert.Equal(new AgentElement("https://example.org/", "Buy", "https://example.org/item", new(1,2,10,20)),
            Resolve("click", """{"element_token":"s1:4","ui_tree_revision":17}"""));
        Assert.Equal(new AgentElement("https://example.org/", "Go", null, new(3,4,20,15)),
            Resolve("run_steps", """{"steps":[{"click":{"element_token":"s1:6"}}]}"""));
        Assert.Null(Resolve("run_steps", """{"steps":[{"tool":"set_value","args":{"element_token":"s1:3"}}]}"""));
    }

    [Theory]
    [InlineData("Edit", false)]
    [InlineData("Delete", true)]
    public void PartialTreesCannotAuthorizeEitherTheGroupOrItsVisibleChild(string label, bool truncated)
    {
        var state = JsonNode.Parse("""
            {"snapshot_id":"g","elements":[
                {"element_index":0,"role":"Document","value":"https://example.org/"},
                {"element_index":1,"parent_index":0,"role":"Group","enabled":true,"element_token":"g:1"},
                {"element_index":2,"parent_index":1,"role":"Button","enabled":true,"element_token":"g:2",
                 "frame":{"x":10,"y":12,"w":52,"h":15}}]}
            """)!.AsObject();
        state["elements"]![2]!["label"] = label;
        state["truncated"] = truncated;
        state["elements_complete"] = false;
        var snapshot = AgentSnapshot.Read(state);
        var args = new JsonObject { ["element_token"] = "g:1" };
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", args, snapshot));
        args["element_token"] = "g:2";
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", args, snapshot));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("enabled")]
    [InlineData("element_token")]
    [InlineData("frame")]
    public void RemovingOrReorderingRowsCannotMakeObservedDuplicatesUnique(string? missing)
    {
        var tree = JsonNode.Parse("""
            {"snapshot_id":"row","elements_complete":true,"elements":[
                {"element_index":0,"role":"Document","value":"https://example.org/"},
                {"element_index":1,"parent_index":0,"role":"Button","enabled":true,"element_token":"row:1",
                 "label":"Delete","frame":{"x":1,"y":10,"w":80,"h":20}},
                {"element_index":2,"parent_index":0,"role":"Button","enabled":true,"element_token":"row:2",
                 "label":"Delete","frame":{"x":1,"y":40,"w":80,"h":20}}]}
            """)!.AsObject();
        var rows = tree["elements"]!.AsArray();
        var second = rows[2]!.AsObject();
        var replacement = second.DeepClone();
        if (missing == "enabled") second["enabled"] = false;
        else if (missing != null) second.Remove(missing);
        var observed = AgentSnapshot.Read(tree);
        rows[2] = replacement;
        rows.RemoveAt(1);
        replacement["frame"]!["y"] = 10;
        var click = new JsonObject { ["element_token"] = "row:1" };
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", click, observed));
        click["element_token"] = "row:2";
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", click, observed));
        var filtered = AgentSnapshot.Read(tree, filtered: true);
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", click, filtered));
        tree["total_element_count"] = 3;
        var projected = AgentSnapshot.Read(tree);
        Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", click, projected));
        tree["total_element_count"] = 2;
        Assert.Equal("Delete", AgentSnapshot.Resolve("click", click, AgentSnapshot.Read(tree))?.Label);
    }

    [Fact]
    public void RefuseMissingRevisionEvidenceBeforeTheNativeAction()
    {
        var state = AgentSnapshot.Read(JsonNode.Parse("""{"snapshot_id":"s1","elements":[]}""")!.AsObject());
        var args = JsonNode.Parse("""{"element_token":"s1:4","ui_tree_revision":17}""")!.AsObject();
        var error = Assert.Throws<InvalidOperationException>(() => AgentSnapshot.Resolve("click", args, state));
        Assert.Contains("stale_revision", error.Message);
    }

    [Theory]
    [InlineData("set_value", """{"element_token":"s1:1"}""")]
    [InlineData("set_value", """{"element_token":"s1:7"}""")]
    [InlineData("set_value", """{"element_token":"s1:9"}""")]
    [InlineData("click", """{"element_token":"s2:4"}""")]
    [InlineData("click", """{"element_token":"s1:5"}""")]
    [InlineData("click", """{"element_token":"s1:11"}""")]
    [InlineData("set_value", """{"element_token":"s1:13"}""")]
    [InlineData("click", """{"element_token":"s1:4","ui_tree_revision":16}""")]
    [InlineData("run_steps", """{"steps":[{"tool":"click","args":{"element_token":"s1:4","ui_tree_revision":16}}]}""")]
    [InlineData("click", """{"element_token":"s1:8"}""")]
    [InlineData("click", """{"element_token":"s1:4","count":2}""")]
    [InlineData("click", """{"element_token":"s1:4","button":"right"}""")]
    [InlineData("click", """{"x":8,"y":24}""")]
    [InlineData("run_steps", """{"steps":[{"click":{"element_token":"s1:4"}},{"press_key":{"key":"return"}}]}""")]
    [InlineData("run_steps", """{"steps":[{"click":{"element_token":"s1:4"},"expect":[{}]}]}""")]
    public void AmbiguousOrUnsafeClicksDoNotBecomePhysicalClicks(string tool, string args) =>
        Assert.Throws<InvalidOperationException>(() => Resolve(tool, args));

    [Theory]
    [InlineData("""{"click":{"role":"Button","name":"Confirm"}}""")]
    [InlineData("""{"tool":"click","args":{"role":"Button","name":"Confirm"},"timeout_ms":10000}""")]
    [InlineData("""{"tool":"click","name":"Confirm"}""")]
    public void ChromiumStepsCannotWaitForAnElementEvenOnTheCurrentDesktop(string step) =>
        Assert.Throws<InvalidOperationException>(() =>
            AgentInput.SingleStep(JsonNode.Parse("{\"steps\":[" + step + "]}")!.AsObject()));
}
