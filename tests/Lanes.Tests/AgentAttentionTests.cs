using Lanes.Core;
using Xunit;

public class AgentAttentionTests
{
    [Fact]
    public void The_verifier_gets_only_two_canonical_identifiers()
    {
        var environment = Guid.NewGuid();
        var thread = Guid.NewGuid().ToString();
        string link = $"t3-thread://v2/{environment}/{thread}";
        Assert.Equal((environment, thread), AgentAttention.ThreadIds(link));
        foreach (string? invalid in new[] { null, "true", thread, link + "?pin", link + "\n",
            $"t3-thread://v2/{Guid.Empty}/{thread}", $"t3-thread://v2/{environment}/../../example" })
            Assert.Throws<ArgumentException>(() => AgentAttention.ThreadIds(invalid));
    }

    [Theory]
    [InlineData("mcp:launch:aca8187")]
    [InlineData("thread:project:scheduled.read_1")]
    [InlineData("thread:delegated-task:command%3Amcp%3Aexample%253A0")]
    public void Non_UUID_thread_keys_round_trip_literally(string thread)
    {
        var env = Guid.NewGuid();
        Assert.Equal((env, thread), AgentAttention.ThreadIds($"t3-thread://v2/{env}/{thread}"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-option")]
    [InlineData("bad arg")]
    [InlineData("key;other")]
    [InlineData("command$(id)")]
    [InlineData("thread/other")]
    [InlineData("key\n")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Invalid_thread_keys_are_refused(string thread)
    {
        var prefix = $"t3-thread://v2/{Guid.NewGuid()}/";
        Assert.Throws<ArgumentException>(() => AgentAttention.ThreadIds(prefix + thread));
        Assert.Throws<ArgumentException>(() => AgentAttention.ThreadIds(prefix + new string('a', 513)));
    }

    [Fact]
    public void The_handoff_keeps_both_lines_in_the_users_language()
    {
        var a = AgentAttention.Create("  Вход в почту ", " Подтвердите вход. ");
        Assert.Equal("Вход в почту", a.ThreadTitle);
        Assert.Equal("Подтвердите вход.", a.Reason);
    }

    [Theory]
    [InlineData(null, "Sign in")]
    [InlineData("Thread", " ")]
    [InlineData("Thread\nSecond title", "Sign in")]
    [InlineData("Thread", "Sign in\u202e")]
    public void A_handoff_needs_a_title_and_one_plain_instruction(string? title, string? reason) =>
        Assert.Throws<ArgumentException>(() => AgentAttention.Create(title, reason));

    [Fact]
    public void Refuse_long_instructions_before_switching() =>
        Assert.Throws<ArgumentException>(() => AgentAttention.Create("Thread", new string('a', 121)));
}
