using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using NovaOledStudio.Hardware;

namespace NovaOledStudio.Rendering;

public sealed record OledAnimFrame(OledBitmap Bitmap, int DelayMs);

public sealed class CustomAnimationLoader
{
    private const int PropertyTagFrameDelay = 0x5100;

    private string? _loadedKey;
    private List<OledAnimFrame> _frames = new();
    private int _currentIndex;
    private DateTime _lastFrameStepUtc = DateTime.UtcNow;

    public int FrameCount => _frames.Count;
    public string? LastError { get; private set; }

    public OledBitmap? GetCurrentFrame(
        string? filePath,
        int threshold,
        bool dither,
        bool invert,
        bool stretch)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            _loadedKey = null;
            _frames.Clear();
            return null;
        }

        string cacheKey = $"{filePath}|{File.GetLastWriteTimeUtc(filePath).Ticks}|{threshold}|{dither}|{invert}|{stretch}";
        if (cacheKey != _loadedKey)
        {
            Reload(filePath, threshold, dither, invert, stretch);
            _loadedKey = cacheKey;
        }

        if (_frames.Count == 0)
            return null;

        if (_frames.Count == 1)
            return _frames[0].Bitmap;

        var current = _frames[_currentIndex % _frames.Count];
        if ((DateTime.UtcNow - _lastFrameStepUtc).TotalMilliseconds >= current.DelayMs)
        {
            _currentIndex = (_currentIndex + 1) % _frames.Count;
            _lastFrameStepUtc = DateTime.UtcNow;
            current = _frames[_currentIndex];
        }

        return current.Bitmap;
    }

    private void Reload(string path, int threshold, bool dither, bool invert, bool stretch)
    {
        _frames.Clear();
        _currentIndex = 0;
        _lastFrameStepUtc = DateTime.UtcNow;
        LastError = null;

        try
        {
            using var img = Image.FromFile(path);
            bool hasTimeFrames = img.FrameDimensionsList.Any(g => g == FrameDimension.Time.Guid);
            int count = hasTimeFrames ? img.GetFrameCount(FrameDimension.Time) : 1;

            int[] delaysMs = ExtractGifDelays(img, count);

            for (int i = 0; i < count; i++)
            {
                if (hasTimeFrames)
                    img.SelectActiveFrame(FrameDimension.Time, i);

                using var frameBmp = new Bitmap(img.Width, img.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(frameBmp))
                {
                    g.Clear(Color.Black);
                    g.DrawImage(img, 0, 0, img.Width, img.Height);
                }

                var oled = OledBitmap.FromGdiBitmapFitted(
                    frameBmp,
                    OledBitmap.ScreenWidth,
                    OledBitmap.ScreenHeight,
                    threshold,
                    dither,
                    invert,
                    stretch);

                _frames.Add(new OledAnimFrame(oled, delaysMs[i]));
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _frames.Clear();
        }
    }

    private static int[] ExtractGifDelays(Image img, int count)
    {
        int[] delays = Enumerable.Repeat(80, Math.Max(1, count)).ToArray();
        try
        {
            if (img.PropertyIdList.Contains(PropertyTagFrameDelay))
            {
                var prop = img.GetPropertyItem(PropertyTagFrameDelay);
                if (prop?.Value is { Length: >= 4 } bytes)
                {
                    for (int i = 0; i < count && (i * 4 + 3) < bytes.Length; i++)
                    {
                        int centiseconds = BitConverter.ToInt32(bytes, i * 4);
                        int ms = centiseconds * 10;
                        delays[i] = ms < 30 ? 70 : Math.Min(ms, 5000);
                    }
                }
            }
        }
        catch { }
        return delays;
    }
}
