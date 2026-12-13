using Lanes.Core;
using Xunit;

namespace Lanes.Tests;

public class PixelDrawTests
{
    [Fact]
    public void FillRoundRect_PaintsCenterAndLeavesOutsideCornersClear()
    {
        var buf = new uint[40 * 40];
        PixelDraw.FillRoundRect(buf, 40, 40, 4, 4, 32, 32, 8, 0xFF4CC2FF);

        Assert.Equal(0xFF4CC2FFu, buf[20 * 40 + 20]);
        Assert.Equal(0u, buf[4 * 40 + 4]); // rounded corner cuts the outer pixel
        Assert.Equal(0u, buf[0]);
    }

    [Fact]
    public void FillRoundRect_PremultipliedBlendRespectsClip()
    {
        var buf = new uint[30 * 30];
        PixelDraw.FillRoundRect(buf, 30, 30, 0, 0, 30, 30, 0, 0xFF202020);
        PixelDraw.FillRoundRect(buf, 30, 30, 0, 0, 30, 30, 0, 0x80FFFFFF, clipTop: 10, clipBottom: 20);

        Assert.Equal(0xFF202020u, buf[5 * 30 + 15]);
        Assert.Equal(0xFF202020u, buf[25 * 30 + 15]);
        uint blended = buf[15 * 30 + 15];
        Assert.Equal(0xFFu, blended >> 24);
        Assert.InRange((blended >> 16) & 0xFF, 130u, 155u);
    }

    [Fact]
    public void FillRoundRect_OutOfBoundsDoesNotThrow()
    {
        var buf = new uint[16 * 16];
        PixelDraw.FillRoundRect(buf, 16, 16, -20, -20, 60, 60, 6, 0x80005FB8);
        Assert.NotEqual(0u, buf[8 * 16 + 8]);
    }
}
