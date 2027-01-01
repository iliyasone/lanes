using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Lanes.Core;

namespace Lanes;

// An HTTP bridge may serve several T3 installations. The adapter has no
// implicit "current thread". Only the operator's local verifier can confirm
// a pin and supply the title, never a flag or title asserted by a caller.
static class ThreadPin
{
    static readonly string? Check = Environment.GetEnvironmentVariable("LANES_T3_PIN_CHECK");
    internal static bool Required => Check != null;
    internal const string Link = "lanes_thread";
    internal const string Hint = "Pin the calling T3 thread with t3_thread_organize first. " +
        "Pass the bare t3-thread:// URL from t3_thread_list. Keep existing pins. Release your own pin when done.";
    internal static readonly object Schema = new { type = "string", description = Hint };

    internal static string Title(JsonObject args)
    {
        if (!Required) return (string?)args["thread_title"] ?? "";
        var (environment, thread) = AgentAttention.ThreadIds((string?)args[Link]);
        if (string.IsNullOrWhiteSpace(Check) || !Path.IsPathFullyQualified(Check))
            throw new InvalidOperationException("T3 pin verifier unavailable. Leave focus alone and ask in the pinned chat.");
        var start = new ProcessStartInfo("python.exe")
        {
            ArgumentList = { "-I", "-X", "utf8", Check, environment.ToString(), thread },
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        try
        {
            using var p = Process.Start(start)!;
            _ = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
            var title = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(9000)) p.Kill(entireProcessTree: true);
            else if (p.ExitCode == 0 && title.Wait(500) && !string.IsNullOrWhiteSpace(title.Result))
                return title.Result.Trim();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { }
        throw new InvalidOperationException("T3 pin not verified. " + Hint);
    }
}
