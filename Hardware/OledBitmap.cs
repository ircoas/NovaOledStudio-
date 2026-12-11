using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;

namespace NovaOledStudio.Hardware;

public sealed class OledBitmap
{
    public const int ScreenWidth = 128;
    public const int ScreenHeight = 64;

    public int Width { get; }
    public int Height { get; }
    private readonly bool[] _pixels;

    public OledBitmap(int width = ScreenWidth, int height = ScreenHeight)
    {
        Width = width;
        Height = height;
        _pixels = new bool[width * height];
    }

    public bool GetPixel(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return false;
        return _pixels[y * Width + x];
    }

    public void SetPixel(int x, int y, bool on = true)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) return;
        _pixels[y * Width + x] = on;
    }

    public void Clear(bool on = false)
    {
        Array.Fill(_pixels, on);
    }

    public void Invert()
    {
        for (int i = 0; i < _pixels.Length; i++)
            _pixels[i] = !_pixels[i];
    }

    public OledBitmap Clone()
    {
        var copy = new OledBitmap(Width, Height);
        Array.Copy(_pixels, copy._pixels, _pixels.Length);
        return copy;
    }

    public bool ContentEquals(OledBitmap? other)
    {
        if (other is null || other.Width != Width || other.Height != Height)
            return false;
        return _pixels.AsSpan().SequenceEqual(other._pixels);
    }

    public double LitRatio()
    {
        if (_pixels.Length == 0) return 0;
        int lit = 0;
        for (int i = 0; i < _pixels.Length; i++)
        {
            if (_pixels[i]) lit++;
        }
        return (double)lit / _pixels.Length;
    }

    public void Blit(OledBitmap src, int dstX, int dstY, bool opaque = false)
    {
        for (int sy = 0; sy < src.Height; sy++)
        {
            int ty = dstY + sy;
            if ((uint)ty >= (uint)Height) continue;
            for (int sx = 0; sx < src.Width; sx++)
            {
                int tx = dstX + sx;
                if ((uint)tx >= (uint)Width) continue;
                bool val = src._pixels[sy * src.Width + sx];
                if (opaque)
                    _pixels[ty * Width + tx] = val;
                else if (val)
                    _pixels[ty * Width + tx] = true;
            }
        }
    }

    public OledBitmap Shifted(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return Clone();
        var dst = new OledBitmap(Width, Height);
        dst.Blit(this, dx, dy, opaque: true);
        return dst;
    }

    public void DrawHLine(int x, int y, int length, bool on = true)
    {
        for (int i = 0; i < length; i++)
            SetPixel(x + i, y, on);
    }

    public void DrawVLine(int x, int y, int length, bool on = true)
    {
        for (int i = 0; i < length; i++)
            SetPixel(x, y + i, on);
    }

    public void DrawRect(int x, int y, int w, int h, bool on = true)
    {
        if (w <= 0 || h <= 0) return;
        DrawHLine(x, y, w, on);
        DrawHLine(x, y + h - 1, w, on);
        DrawVLine(x, y, h, on);
        DrawVLine(x + w - 1, y, h, on);
    }

    public void FillRect(int x, int y, int w, int h, bool on = true)
    {
        for (int dy = 0; dy < h; dy++)
            for (int dx = 0; dx < w; dx++)
                SetPixel(x + dx, y + dy, on);
    }

    public void DrawLine(int x0, int y0, int x1, int y1, bool on = true, int thickness = 1)
    {
        int dx = Math.Abs(x1 - x0);
        int sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0);
        int sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;

        while (true)
        {
            if (thickness <= 1)
                SetPixel(x0, y0, on);
            else
                FillRect(x0 - thickness / 2, y0 - thickness / 2, thickness, thickness, on);

            if (x0 == x1 && y0 == y1) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    public void DrawCircle(int cx, int cy, int radius, bool filled = false, bool on = true)
    {
        if (radius <= 0)
        {
            SetPixel(cx, cy, on);
            return;
        }

        if (filled)
        {
            int r2 = radius * radius;
            for (int dy = -radius; dy <= radius; dy++)
                for (int dx = -radius; dx <= radius; dx++)
                    if (dx * dx + dy * dy <= r2)
                        SetPixel(cx + dx, cy + dy, on);
            return;
        }

        int x = radius;
        int y = 0;
        int decision = 1 - x;
        while (y <= x)
        {
            SetPixel(cx + x, cy + y, on);
            SetPixel(cx + y, cy + x, on);
            SetPixel(cx - y, cy + x, on);
            SetPixel(cx - x, cy + y, on);
            SetPixel(cx - x, cy - y, on);
            SetPixel(cx - y, cy - x, on);
            SetPixel(cx + y, cy - x, on);
            SetPixel(cx + x, cy - y, on);
            y++;
            if (decision <= 0)
                decision += 2 * y + 1;
            else
            {
                x--;
                decision += 2 * (y - x) + 1;
            }
        }
    }

    public void MirrorHorizontal()
    {
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width / 2; x++)
            {
                int opp = Width - 1 - x;
                bool left = GetPixel(x, y);
                bool right = GetPixel(opp, y);
                SetPixel(x, y, right);
                SetPixel(opp, y, left);
            }
        }
    }

    public static OledBitmap FromRowMajorMsbBytes(byte[] bytes, int width = ScreenWidth, int height = ScreenHeight)
    {
        var bmp = new OledBitmap(width, height);
        int totalBits = Math.Min(width * height, bytes.Length * 8);
        for (int bitIndex = 0; bitIndex < totalBits; bitIndex++)
        {
            bool on = (bytes[bitIndex / 8] & (0x80 >> (bitIndex % 8))) != 0;
            if (on)
                bmp._pixels[bitIndex] = true;
        }
        return bmp;
    }

    public void DrawProgressBar(int x, int y, int w, int h, double progress)
    {
        progress = Math.Clamp(progress, 0.0, 1.0);
        DrawRect(x, y, w, h, true);
        int innerW = Math.Max(0, w - 4);
        int fillW = (int)Math.Round(innerW * progress);
        if (fillW > 0 && h >= 5)
            FillRect(x + 2, y + 2, fillW, h - 4, true);
        else if (fillW > 0)
            FillRect(x + 1, y + 1, Math.Min(w - 2, fillW), Math.Max(1, h - 2), true);
    }

    public void ApplyCheckerboardLimiter()
    {
        // Cuts lit pixel load in half on overly bright solid white regions
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                if (((x + y) & 1) == 1 && GetPixel(x, y))
                {
                    // Only dim interior of solid white 3x3 blocks so thin text remains crisp
                    if (GetPixel(x - 1, y) && GetPixel(x + 1, y) && GetPixel(x, y - 1) && GetPixel(x, y + 1))
                        SetPixel(x, y, false);
                }
            }
        }
    }

    /// <summary>
    /// Row-major MSB-first byte array for SteelSeries GameSense API (e.g. 128x64 = 1024 bytes, 128x52 = 832 bytes).
    /// </summary>
    public byte[] ToRowMajorMsbBytes(int targetHeight = ScreenHeight)
    {
        int totalBits = Width * targetHeight;
        byte[] result = new byte[(totalBits + 7) / 8];
        int yOffset = Math.Max(0, (Height - targetHeight) / 2);

        for (int y = 0; y < targetHeight; y++)
        {
            int sy = y + yOffset;
            for (int x = 0; x < Width; x++)
            {
                if (GetPixel(x, sy))
                {
                    int bitIndex = y * Width + x;
                    result[bitIndex / 8] |= (byte)(0x80 >> (bitIndex % 8));
                }
            }
        }
        return result;
    }

    public static OledBitmap RenderTextBitmap(string text, string fontFamily, float fontSizePx, FontStyle style = FontStyle.Regular)
    {
        if (string.IsNullOrEmpty(text))
            return new OledBitmap(1, 1);

        // Prefer Tahoma for small 1-bit monochrome text because Tahoma contains hand-tuned 1-bit pixel hinting tables
        string actualFamily = (fontFamily == "Segoe UI" && fontSizePx <= 15f) ? "Tahoma" : fontFamily;

        using var font = new Font(actualFamily, fontSizePx, style, GraphicsUnit.Pixel);
        using var dummy = new Bitmap(1, 1, PixelFormat.Format32bppArgb);
        using var gMeasure = Graphics.FromImage(dummy);
        gMeasure.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        using var fmt = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap
        };

        SizeF measured = gMeasure.MeasureString(text, font, 2048, fmt);
        int w = Math.Max(1, (int)Math.Ceiling(measured.Width) + 2);
        int h = Math.Max(1, (int)Math.Ceiling(measured.Height) + 2);

        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.TextRenderingHint = fontSizePx <= 13f
                ? TextRenderingHint.SingleBitPerPixelGridFit
                : TextRenderingHint.AntiAliasGridFit;
            g.DrawString(text, font, Brushes.White, 0, 0, fmt);
        }

        int thresh = fontSizePx <= 13f ? 100 : 132;
        return FromGdiBitmapExact(bmp, threshold: thresh, dither: false, invert: false);
    }

    public static OledBitmap FromGdiBitmapFitted(
        Bitmap source,
        int targetW = ScreenWidth,
        int targetH = ScreenHeight,
        int threshold = 128,
        bool dither = true,
        bool invert = false,
        bool stretchToFill = false)
    {
        using var canvas = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(canvas))
        {
            g.Clear(invert ? Color.White : Color.Black);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (stretchToFill || source.Width <= 0 || source.Height <= 0)
            {
                g.DrawImage(source, 0, 0, targetW, targetH);
            }
            else
            {
                double scale = Math.Min((double)targetW / source.Width, (double)targetH / source.Height);
                int drawW = Math.Max(1, (int)Math.Round(source.Width * scale));
                int drawH = Math.Max(1, (int)Math.Round(source.Height * scale));
                int drawX = (targetW - drawW) / 2;
                int drawY = (targetH - drawH) / 2;
                g.DrawImage(source, drawX, drawY, drawW, drawH);
            }
        }

        return FromGdiBitmapExact(canvas, threshold, dither, invert);
    }

    public static OledBitmap FromGdiBitmapExact(Bitmap bmp, int threshold = 128, bool dither = false, bool invert = false)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        float[,] lum = new float[w, h];

        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int stride = Math.Abs(data.Stride);
            byte[] raw = new byte[stride * h];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, raw, 0, raw.Length);

            for (int y = 0; y < h; y++)
            {
                int row = y * stride;
                for (int x = 0; x < w; x++)
                {
                    int idx = row + x * 4;
                    byte b = raw[idx];
                    byte g = raw[idx + 1];
                    byte r = raw[idx + 2];
                    byte a = raw[idx + 3];

                    float alpha = a / 255f;
                    float gray = (0.299f * r + 0.587f * g + 0.114f * b) * alpha;
                    if (invert)
                        gray = 255f - gray;
                    lum[x, y] = gray;
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        var oled = new OledBitmap(w, h);
        float thresh = Math.Clamp(threshold, 1, 254);

        if (!dither)
        {
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    oled.SetPixel(x, y, lum[x, y] >= thresh);
        }
        else
        {
            // Floyd-Steinberg 1-bit dithering
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float oldVal = lum[x, y];
                    bool on = oldVal >= thresh;
                    float newVal = on ? 255f : 0f;
                    oled.SetPixel(x, y, on);
                    float err = oldVal - newVal;

                    if (x + 1 < w) lum[x + 1, y] += err * (7f / 16f);
                    if (y + 1 < h)
                    {
                        if (x > 0) lum[x - 1, y + 1] += err * (3f / 16f);
                        lum[x, y + 1] += err * (5f / 16f);
                        if (x + 1 < w) lum[x + 1, y + 1] += err * (1f / 16f);
                    }
                }
            }
        }

        return oled;
    }
}
