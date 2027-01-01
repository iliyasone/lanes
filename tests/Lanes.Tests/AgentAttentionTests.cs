using Lanes.Core;
using Xunit;

public class AgentAttentionTests
{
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
