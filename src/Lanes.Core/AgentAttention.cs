namespace Lanes.Core;

// Only two short lines of plain text belong on the user's screen.
public sealed record AgentAttention(string ThreadTitle, string Reason)
{
    public static (Guid Environment, Guid Thread) ThreadIds(string? link)
    {
        const string prefix = "t3-thread://v2/";
        if (link != null && link.StartsWith(prefix, StringComparison.Ordinal) && link.Length == prefix.Length + 73 &&
            link[prefix.Length + 36] == '/' && Guid.TryParseExact(link.AsSpan(prefix.Length, 36), "D", out var environment)
            && Guid.TryParseExact(link.AsSpan(prefix.Length + 37), "D", out var thread)
            && environment != Guid.Empty && thread != Guid.Empty) return (environment, thread);
        throw new ArgumentException("Pin this thread with t3_thread_organize and pass its t3-thread:// link as lanes_thread.");
    }

    public static AgentAttention Create(string? title, string? reason)
    {
        static string Line(string? s, string field, int max)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length > max ||
                s.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202A' and <= '\u202E'))
                throw new ArgumentException($"Supply {field} as one short line (up to {max} characters).");
            return s.Trim();
        }
        return new(Line(title, "the calling thread title", 200), Line(reason, "the human step", 120));
    }
}
