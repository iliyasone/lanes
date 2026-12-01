using System.Text.RegularExpressions;

namespace Lanes.Core;

// The brightness keys of an Apple keyboard, as on a Mac: sixteen steps from full to off. Off
// (`Off`) is one step below Windows' lowest brightness, which still shows the picture.
public static class Brightness
{
    public const int Off = -1;

    // Off, then Windows' 0 to 100 in fifteen equal steps.
    static readonly int[] Levels = Enumerable.Range(0, 17)
        .Select(k => k == 0 ? Off : (int)Math.Round((k - 1) * 100.0 / 15, MidpointRounding.AwayFromZero)).ToArray();

    // The level one step up or down from `level` (Off or 0..100); a level between two steps goes
    // to the next step that way.
    public static int Next(int level, int way) => way > 0
        ? Levels.FirstOrDefault(l => l > level, 100)
        : Levels.LastOrDefault(l => l < level, Off);

    // Whether a keyboard's device name is an Apple keyboard's: Apple's vendor ID by USB (05AC)
    // or by Bluetooth (004C, with 0001 before it for a Bluetooth ID, 0002 for a USB one).
    public static bool IsAppleKeyboard(string deviceName) =>
        Regex.IsMatch(deviceName, @"VID_05AC|VID&000205AC|VID&0001004C", RegexOptions.IgnoreCase);
}
