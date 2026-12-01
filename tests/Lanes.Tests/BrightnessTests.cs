using Lanes.Core;
using Xunit;

public class BrightnessTests
{
    [Theory]
    [InlineData(53, 1, 60)]
    [InlineData(53, -1, 47)]
    [InlineData(50, 1, 53)]
    [InlineData(50, -1, 47)]
    [InlineData(7, -1, 0)]
    [InlineData(3, -1, 0)]
    [InlineData(0, -1, Brightness.Off)]
    [InlineData(Brightness.Off, -1, Brightness.Off)]
    [InlineData(Brightness.Off, 1, 0)]
    [InlineData(0, 1, 7)]
    [InlineData(97, 1, 100)]
    [InlineData(100, 1, 100)]
    public void ItStepsAsAMacDoes(int level, int way, int next) => Assert.Equal(next, Brightness.Next(level, way));

    [Fact]
    public void SixteenStepsGoFromFullToOff()
    {
        int level = 100, presses = 0;
        while (level != Brightness.Off && presses < 20) { level = Brightness.Next(level, -1); presses++; }
        Assert.Equal(16, presses);
        while (level < 100 && presses < 40) { level = Brightness.Next(level, 1); presses++; }
        Assert.Equal(32, presses);
    }

    [Theory]
    [InlineData(@"\\?\HID#VID_05AC&PID_0221&MI_00#9&269d941e&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}", true)]
    [InlineData(@"\\?\HID#{00001124-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&029c#9&1&0000#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}", true)]
    [InlineData(@"\\?\ACPI#ATK3001#4&107453ce&0#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}", false)]
    [InlineData(@"\\?\HID#VID_046D&PID_C52B&MI_00#8&2a0f&0&0000#{884b96c3-56ef-11d1-bc8c-00a0c91405dd}", false)]
    public void ItKnowsAnAppleKeyboard(string name, bool apple) => Assert.Equal(apple, Brightness.IsAppleKeyboard(name));
}
