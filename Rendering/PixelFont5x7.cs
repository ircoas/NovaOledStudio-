using NovaOledStudio.Hardware;

namespace NovaOledStudio.Rendering;

/// <summary>
/// Hand-crafted 5x7 monochrome bitmap pixel font with full Turkish uppercase & symbol support.
/// Produces 100% razor-sharp pixel-aligned text at 1x (5x7), 2x (10x14), or 3x (15x21) without GDI jaggedness.
/// </summary>
public static class PixelFont5x7
{
    // Each glyph is 5 columns wide; each byte represents a column (bit 0 = top row y=0, bit 6 = bottom row y=6).
    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        [' '] = new byte[] { 0x00, 0x00, 0x00, 0x00, 0x00 },
        ['0'] = new byte[] { 0x3E, 0x51, 0x49, 0x45, 0x3E },
        ['1'] = new byte[] { 0x00, 0x42, 0x7F, 0x40, 0x00 },
        ['2'] = new byte[] { 0x42, 0x61, 0x51, 0x49, 0x46 },
        ['3'] = new byte[] { 0x21, 0x41, 0x45, 0x4B, 0x31 },
        ['4'] = new byte[] { 0x18, 0x14, 0x12, 0x7F, 0x10 },
        ['5'] = new byte[] { 0x27, 0x45, 0x45, 0x45, 0x39 },
        ['6'] = new byte[] { 0x3C, 0x4A, 0x49, 0x49, 0x30 },
        ['7'] = new byte[] { 0x01, 0x71, 0x09, 0x05, 0x03 },
        ['8'] = new byte[] { 0x36, 0x49, 0x49, 0x49, 0x36 },
        ['9'] = new byte[] { 0x06, 0x49, 0x49, 0x29, 0x1E },

        ['A'] = new byte[] { 0x7E, 0x11, 0x11, 0x11, 0x7E },
        ['B'] = new byte[] { 0x7F, 0x49, 0x49, 0x49, 0x36 },
        ['C'] = new byte[] { 0x3E, 0x41, 0x41, 0x41, 0x22 },
        ['Ç'] = new byte[] { 0x1E, 0x21, 0x61, 0x21, 0x12 },
        ['D'] = new byte[] { 0x7F, 0x41, 0x41, 0x22, 0x1C },
        ['E'] = new byte[] { 0x7F, 0x49, 0x49, 0x49, 0x41 },
        ['F'] = new byte[] { 0x7F, 0x09, 0x09, 0x09, 0x01 },
        ['G'] = new byte[] { 0x3E, 0x41, 0x49, 0x49, 0x7A },
        ['Ğ'] = new byte[] { 0x3C, 0x42, 0x4B, 0x4B, 0x78 },
        ['H'] = new byte[] { 0x7F, 0x08, 0x08, 0x08, 0x7F },
        ['I'] = new byte[] { 0x00, 0x41, 0x7F, 0x41, 0x00 },
        ['İ'] = new byte[] { 0x00, 0x44, 0x7D, 0x44, 0x00 },
        ['J'] = new byte[] { 0x20, 0x40, 0x41, 0x3F, 0x01 },
        ['K'] = new byte[] { 0x7F, 0x08, 0x14, 0x22, 0x41 },
        ['L'] = new byte[] { 0x7F, 0x40, 0x40, 0x40, 0x40 },
        ['M'] = new byte[] { 0x7F, 0x02, 0x0C, 0x02, 0x7F },
        ['N'] = new byte[] { 0x7F, 0x04, 0x08, 0x10, 0x7F },
        ['O'] = new byte[] { 0x3E, 0x41, 0x41, 0x41, 0x3E },
        ['Ö'] = new byte[] { 0x3C, 0x43, 0x42, 0x43, 0x3C },
        ['P'] = new byte[] { 0x7F, 0x09, 0x09, 0x09, 0x06 },
        ['Q'] = new byte[] { 0x3E, 0x41, 0x51, 0x21, 0x5E },
        ['R'] = new byte[] { 0x7F, 0x09, 0x19, 0x29, 0x46 },
        ['S'] = new byte[] { 0x46, 0x49, 0x49, 0x49, 0x31 },
        ['Ş'] = new byte[] { 0x26, 0x29, 0x69, 0x29, 0x12 },
        ['T'] = new byte[] { 0x01, 0x01, 0x7F, 0x01, 0x01 },
        ['U'] = new byte[] { 0x3F, 0x40, 0x40, 0x40, 0x3F },
        ['Ü'] = new byte[] { 0x3C, 0x41, 0x40, 0x41, 0x3C },
        ['V'] = new byte[] { 0x1F, 0x20, 0x40, 0x20, 0x1F },
        ['W'] = new byte[] { 0x3F, 0x40, 0x38, 0x40, 0x3F },
        ['X'] = new byte[] { 0x63, 0x14, 0x08, 0x14, 0x63 },
        ['Y'] = new byte[] { 0x07, 0x08, 0x70, 0x08, 0x07 },
        ['Z'] = new byte[] { 0x61, 0x51, 0x49, 0x45, 0x43 },

        [':'] = new byte[] { 0x00, 0x00, 0x36, 0x36, 0x00 },
        ['.'] = new byte[] { 0x00, 0x60, 0x60, 0x00, 0x00 },
        [','] = new byte[] { 0x00, 0x40, 0x30, 0x00, 0x00 },
        ['-'] = new byte[] { 0x08, 0x08, 0x08, 0x08, 0x08 },
        ['/'] = new byte[] { 0x20, 0x10, 0x08, 0x04, 0x02 },
        ['%'] = new byte[] { 0x23, 0x13, 0x08, 0x64, 0x62 },
        ['°'] = new byte[] { 0x00, 0x06, 0x09, 0x09, 0x06 },
        ['•'] = new byte[] { 0x00, 0x18, 0x18, 0x00, 0x00 },
        ['|'] = new byte[] { 0x00, 0x00, 0x7F, 0x00, 0x00 },
        ['('] = new byte[] { 0x00, 0x1C, 0x22, 0x41, 0x00 },
        [')'] = new byte[] { 0x00, 0x41, 0x22, 0x1C, 0x00 },
        ['+'] = new byte[] { 0x08, 0x08, 0x3E, 0x08, 0x08 },
        ['&'] = new byte[] { 0x36, 0x49, 0x55, 0x22, 0x50 },
        ['!'] = new byte[] { 0x00, 0x00, 0x5F, 0x00, 0x00 },
        ['?'] = new byte[] { 0x02, 0x01, 0x51, 0x09, 0x06 },
        ['#'] = new byte[] { 0x14, 0x7F, 0x14, 0x7F, 0x14 },
        ['_'] = new byte[] { 0x40, 0x40, 0x40, 0x40, 0x40 },
        ['↓'] = new byte[] { 0x10, 0x20, 0x7F, 0x20, 0x10 },
        ['↑'] = new byte[] { 0x04, 0x02, 0x7F, 0x02, 0x04 },
    };

    public static int MeasureWidth(string text, int scale = 1, int charSpacing = 1)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int totalCols = 0;
        foreach (char raw in text)
        {
            char c = NormalizeChar(raw);
            totalCols += GetGlyphWidth(c) * scale + charSpacing * scale;
        }
        return Math.Max(0, totalCols - charSpacing * scale);
    }

    public static void DrawText(OledBitmap canvas, string text, int x, int y, int scale = 1, bool on = true, int charSpacing = 1)
    {
        if (string.IsNullOrEmpty(text)) return;

        int cursorX = x;
        foreach (char raw in text)
        {
            char c = NormalizeChar(raw);
            if (!Glyphs.TryGetValue(c, out byte[]? cols))
                cols = Glyphs[' '];

            var (trimStart, trimCount) = GetTrimBounds(c, cols);
            for (int i = 0; i < trimCount; i++)
            {
                byte colBits = cols[trimStart + i];
                for (int row = 0; row < 7; row++)
                {
                    if ((colBits & (1 << row)) != 0)
                    {
                        if (scale == 1)
                            canvas.SetPixel(cursorX + i, y + row, on);
                        else
                            canvas.FillRect(cursorX + i * scale, y + row * scale, scale, scale, on);
                    }
                }
            }

            cursorX += trimCount * scale + charSpacing * scale;
        }
    }

    public static void DrawSpotifyWavesIcon(OledBitmap canvas, int x, int y)
    {
        // Crisp 10x9 iconic 3-wave audio emblem
        canvas.DrawHLine(x + 1, y + 1, 8, true);
        canvas.SetPixel(x, y + 2, true);
        canvas.SetPixel(x + 9, y + 2, true);

        canvas.DrawHLine(x + 2, y + 4, 6, true);
        canvas.SetPixel(x + 1, y + 5, true);
        canvas.SetPixel(x + 8, y + 5, true);

        canvas.DrawHLine(x + 3, y + 7, 4, true);
    }

    public static void DrawPlayBadgeIcon(OledBitmap canvas, int x, int y)
    {
        // Crisp 9x7 play triangle
        for (int row = 0; row < 7; row++)
        {
            int len = 4 - Math.Abs(3 - row);
            canvas.DrawHLine(x + 1, y + row, len * 2 - 1, true);
        }
    }

    private static int GetGlyphWidth(char c)
    {
        if (!Glyphs.TryGetValue(c, out byte[]? cols))
            return 3;
        return GetTrimBounds(c, cols).Count;
    }

    private static (int Start, int Count) GetTrimBounds(char c, byte[] cols)
    {
        if (c == ' ') return (0, 3);
        if (c is ':' or '.' or ',' or '|' or '•' or '!') return (1, 3);
        if (c is '1' or 'I' or 'İ') return (1, 3);
        if (c is '(' or ')') return (1, 3);
        return (0, 5);
    }

    private static char NormalizeChar(char c)
    {
        return c switch
        {
            'ç' => 'Ç',
            'ğ' => 'Ğ',
            'ı' => 'I',
            'i' => 'İ',
            'ö' => 'Ö',
            'ş' => 'Ş',
            'ü' => 'Ü',
            _ => char.ToUpperInvariant(c)
        };
    }
}
