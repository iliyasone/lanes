namespace Lanes.Core;

// Draws anti-aliased rounded rectangles straight into a premultiplied BGRA pixel buffer.
// Used for the small lane pill during swipes so it never stalls the GPU with an offscreen readback.
public static class PixelDraw
{
    public static void FillRoundRect(Span<uint> pixels, int width, int height,
        float x, float y, float w, float h, float radius, uint argb,
        float clipTop = float.NegativeInfinity, float clipBottom = float.PositiveInfinity)
    {
        if (w <= 0 || h <= 0 || width <= 0 || height <= 0) return;
        float srcA = ((argb >> 24) & 0xFF) / 255f;
        if (srcA <= 0.001f) return;
        float srcR = ((argb >> 16) & 0xFF) / 255f;
        float srcG = ((argb >> 8) & 0xFF) / 255f;
        float srcB = (argb & 0xFF) / 255f;

        float r = MathF.Min(MathF.Max(0, radius), MathF.Min(w, h) * 0.5f);
        float yMin = MathF.Max(y - 1f, clipTop);
        float yMax = MathF.Min(y + h + 1f, clipBottom);
        int x0 = Math.Clamp((int)MathF.Floor(x - 1f), 0, width);
        int x1 = Math.Clamp((int)MathF.Ceiling(x + w + 1f), 0, width);
        int y0 = Math.Clamp((int)MathF.Floor(yMin), 0, height);
        int y1 = Math.Clamp((int)MathF.Ceiling(yMax), 0, height);
        if (x0 >= x1 || y0 >= y1) return;

        float halfW = w * 0.5f, halfH = h * 0.5f;
        float cx = x + halfW, cy = y + halfH;
        float innerW = halfW - r, innerH = halfH - r;

        for (int py = y0; py < y1; py++)
        {
            float cyPos = py + 0.5f;
            float clipCov = 1f;
            if (clipTop > float.NegativeInfinity)
                clipCov = MathF.Min(clipCov, Math.Clamp(py + 1f - clipTop, 0f, 1f));
            if (clipBottom < float.PositiveInfinity)
                clipCov = MathF.Min(clipCov, Math.Clamp(clipBottom - py, 0f, 1f));
            if (clipCov <= 0f) continue;

            float dy = MathF.Abs(cyPos - cy) - innerH;
            int rowOff = py * width;
            for (int px = x0; px < x1; px++)
            {
                float dx = MathF.Abs(px + 0.5f - cx) - innerW;
                float dist = dx > 0f && dy > 0f
                    ? MathF.Sqrt(dx * dx + dy * dy) - r
                    : MathF.Max(dx, dy) - r;
                float cov = Math.Clamp(0.5f - dist, 0f, 1f) * clipCov;
                if (cov <= 0f) continue;

                float a = srcA * cov;
                if (a >= 0.998f)
                {
                    uint rr = (uint)(srcR * 255f + 0.5f);
                    uint gg = (uint)(srcG * 255f + 0.5f);
                    uint bb = (uint)(srcB * 255f + 0.5f);
                    pixels[rowOff + px] = 0xFF000000u | (rr << 16) | (gg << 8) | bb;
                    continue;
                }

                // Premultiplied Porter-Duff src-over.
                uint dst = pixels[rowOff + px];
                float inv = 1f - a;
                float outA = a + ((dst >> 24) & 0xFF) * (inv / 255f);
                float outR = srcR * a + ((dst >> 16) & 0xFF) * (inv / 255f);
                float outG = srcG * a + ((dst >> 8) & 0xFF) * (inv / 255f);
                float outB = srcB * a + (dst & 0xFF) * (inv / 255f);

                uint oa = (uint)Math.Clamp(outA * 255f + 0.5f, 0f, 255f);
                uint orr = (uint)Math.Clamp(outR * 255f + 0.5f, 0f, oa);
                uint og = (uint)Math.Clamp(outG * 255f + 0.5f, 0f, oa);
                uint ob = (uint)Math.Clamp(outB * 255f + 0.5f, 0f, oa);
                pixels[rowOff + px] = (oa << 24) | (orr << 16) | (og << 8) | ob;
            }
        }
    }
}
