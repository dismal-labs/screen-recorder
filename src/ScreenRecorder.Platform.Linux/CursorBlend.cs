namespace ScreenRecorder.Platform.Linux;

internal static unsafe class CursorBlend
{
    /// <summary>Draws a premultiplied-ARGB cursor image over a BGRA/BGRX frame, clipped to it.</summary>
    public static void Premultiplied(byte* frame, int stride, int w, int h, int left, int top, int cw, int ch, Func<int, int, uint> pixel)
    {
        for (int y = Math.Max(0, -top); y < ch && top + y < h; y++)
        {
            byte* row = frame + (long)(top + y) * stride;
            for (int x = Math.Max(0, -left); x < cw && left + x < w; x++)
            {
                uint p = pixel(x, y);
                uint a = p >> 24;
                if (a == 0) continue;
                byte* d = row + (left + x) * 4;
                for (int c = 0; c < 3; c++)
                    d[c] = (byte)Math.Min(255, ((p >> (8 * c)) & 0xFF) + (d[c] * (255 - a) + 127) / 255);
            }
        }
    }
}
