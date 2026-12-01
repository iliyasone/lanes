using System.Text.RegularExpressions;

namespace Lanes.Core;

// The brightness keys of an Apple keyboard, as on a Mac: sixteen steps from off to full.
public static class Brightness
{
    public const int Steps = 16;

    // The level (0..100) one step up or down from `level`; a level between two steps goes to the
    // next step that way.
    public static int Next(int level, int way)
    {
        if (way > 0)
        {
            for (int k = 0; k <= Steps; k++) if (Level(k) > level) return Level(k);
            return 100;
        }
        for (int k = Steps; k >= 0; k--) if (Level(k) < level) return Level(k);
        return 0;
    }

    static int Level(int step) => (int)Math.Round(step * 100.0 / Steps, MidpointRounding.AwayFromZero);

    // Whether a keyboard's device name is an Apple keyboard's: Apple's vendor ID by USB (05AC)
    // or by Bluetooth (004C, with 0001 before it for a Bluetooth ID, 0002 for a USB one).
    public static bool IsAppleKeyboard(string deviceName) =>
        Regex.IsMatch(deviceName, @"VID_05AC|VID&000205AC|VID&0001004C", RegexOptions.IgnoreCase);
}
