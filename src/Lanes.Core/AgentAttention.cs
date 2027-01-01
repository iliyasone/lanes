namespace Lanes.Core;

// Only two short lines of plain text belong on the user's screen.
public sealed record AgentAttention(string ThreadTitle, string Reason)
{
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
