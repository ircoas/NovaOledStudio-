using System.Drawing;
using System.Globalization;
using NovaOledStudio.Hardware;
using NovaOledStudio.Models;
using NovaOledStudio.Services;

namespace NovaOledStudio.Rendering;

public sealed class ScreenComposer
{
    private static readonly CultureInfo TrCulture = new("tr-TR");

    private readonly CustomAnimationLoader _animLoader = new();
    private readonly Dictionary<string, (OledBitmap Bmp, DateTime CreatedUtc)> _textCache = new();
    private readonly float[] _bands = new float[WasapiAudioAnalyzer.BandCount];
    private readonly float[] _peaks = new float[WasapiAudioAnalyzer.BandCount];
    private readonly float[] _wave = new float[WasapiAudioAnalyzer.WaveformPoints];

    // Starfield & Matrix rain persistent particle state
    private readonly (double Angle, double Dist, double Speed)[] _stars;
    private readonly int[] _matrixDropsY = new int[32];
    private readonly int[] _matrixSpeeds = new int[32];
    private DateTime _lastMatrixStepUtc = DateTime.UtcNow;

    private string _lastTrackKey = string.Empty;
    private double _titleScrollPx;
    private double _artistScrollPx;
    private DateTime _lastTickUtc = DateTime.UtcNow;
    private double _animPhase;

    public CustomAnimationLoader AnimationLoader => _animLoader;
    public NovaOledProject StudioProject { get; set; }
    public bool IsPixelSweeperActive { get; set; }
    private double _sweeperPos;

    public ScreenComposer(NovaOledProject studioProject)
    {
        StudioProject = studioProject;
        var rng = new Random(147);
        _stars = new (double, double, double)[26];
        for (int i = 0; i < _stars.Length; i++)
            _stars[i] = (rng.NextDouble() * Math.PI * 2.0, rng.NextDouble() * 58.0, 18.0 + rng.NextDouble() * 34.0);

        for (int i = 0; i < _matrixDropsY.Length; i++)
        {
            _matrixDropsY[i] = rng.Next(-64, 64);
            _matrixSpeeds[i] = rng.Next(1, 4);
        }
    }

    public OledBitmap ComposeFrame(
        AppSettings settings,
        MediaTrackInfo? media,
        WasapiAudioAnalyzer audio,
        SystemStatsService stats,
        GameProfileWatcher gameWatcher,
        BurnInGuard burnInGuard,
        bool isStudioLivePreviewForced,
        OledBitmap? activeStudioEditorFrame,
        out string activeSummary)
    {
        var now = DateTime.Now;
        double dt = Math.Clamp((DateTime.UtcNow - _lastTickUtc).TotalSeconds, 0.0, 0.25);
        _lastTickUtc = DateTime.UtcNow;
        _animPhase += dt * 4.5;

        audio.Gain = settings.VisualizerGain;
        audio.GetSpectrumSnapshot(_bands, _peaks, _wave);
        PruneTextCacheIfNeeded();

        if (IsPixelSweeperActive)
        {
            activeSummary = "OLED Piksel Yenileyici / İz Yumuşatıcı Çalışıyor...";
            return RenderPixelSweeperFrame(dt);
        }

        if (burnInGuard.ShouldBlankForProtection(settings, out string sleepReason))
        {
            activeSummary = sleepReason;
            return new OledBitmap();
        }

        // If user is actively painting on the Pixel Studio canvas with "Canlı Göster" toggled
        if (isStudioLivePreviewForced && activeStudioEditorFrame is not null)
        {
            activeSummary = $"Piksel Stüdyosu Canlı Çizim: {StudioProject.Title}";
            var (sx0, sy0) = burnInGuard.GetCurrentPixelOffset(settings.PixelShift);
            return activeStudioEditorFrame.Shifted(sx0, sy0);
        }

        // Check Game / App Auto-Profile Rules first
        var activeGameRule = gameWatcher.EvaluateActiveRule(settings);
        if (activeGameRule is not null)
        {
            string rulePrefix = $"Oyun Profili ({activeGameRule.DisplayLabel})";
            switch (activeGameRule.Action)
            {
                case GameProfileAction.BlankScreen:
                    activeSummary = $"{rulePrefix} → Ekran Karartıldı";
                    return new OledBitmap();
                case GameProfileAction.HardwareMonitor:
                    stats.SampleIfDue();
                    var hwFrame = RenderHardwareScreen(settings, stats, now);
                    activeSummary = $"{rulePrefix} → Donanım HUD";
                    return ApplyPostProtection(hwFrame, settings, burnInGuard);
                case GameProfileAction.AudioVisualizer:
                    var visFrame = RenderVisualizerScreen(settings.VisualizerStyle, media, now, dt);
                    activeSummary = $"{rulePrefix} → Ses Visualizer";
                    return ApplyPostProtection(visFrame, settings, burnInGuard);
                case GameProfileAction.ClockOnly:
                    var clkFrame = RenderClockScreen(settings, now);
                    activeSummary = $"{rulePrefix} → Saat";
                    return ApplyPostProtection(clkFrame, settings, burnInGuard);
            }
        }

        OledBitmap rawFrame;
        bool isMediaPlaying = media is { IsPlaying: true } && !string.IsNullOrWhiteSpace(media.Title);

        switch (settings.DisplayMode)
        {
            case OledDisplayMode.SmartAuto:
                if (isMediaPlaying && media is not null)
                {
                    rawFrame = RenderMediaScreen(media, settings.UseHybridSpectrumInMedia, now, dt);
                    activeSummary = $"{media.SourceBadge}: {media.Title}";
                }
                else if (audio.IsAudioPlaying && settings.SmartIdleFallback == OledDisplayMode.AudioVisualizer)
                {
                    rawFrame = RenderVisualizerScreen(settings.VisualizerStyle, media, now, dt);
                    activeSummary = "Canlı Ses Visualizer";
                }
                else
                {
                    rawFrame = RenderSmartFallback(settings, stats, media, now, dt, out activeSummary);
                }
                break;

            case OledDisplayMode.AudioVisualizer:
                rawFrame = RenderVisualizerScreen(settings.VisualizerStyle, media, now, dt);
                activeSummary = audio.IsAudioPlaying ? "Canlı Ses Visualizer (Aktif)" : "Ses Visualizer (Ses Bekleniyor)";
                break;

            case OledDisplayMode.MediaOnly:
                if (isMediaPlaying && media is not null)
                {
                    rawFrame = RenderMediaScreen(media, settings.UseHybridSpectrumInMedia, now, dt);
                    activeSummary = $"{media.SourceBadge}: {media.Title}";
                }
                else
                {
                    activeSummary = "Medya Yok (OLED Dinlenmede)";
                    return new OledBitmap();
                }
                break;

            case OledDisplayMode.ClockAndCalendar:
                rawFrame = RenderClockScreen(settings, now);
                activeSummary = "Saat & Takvim";
                break;

            case OledDisplayMode.HardwareMonitor:
                stats.SampleIfDue();
                rawFrame = RenderHardwareScreen(settings, stats, now);
                string gpuTmp = stats.GpuTempC.HasValue ? $" {stats.GpuTempC:0}°C" : "";
                activeSummary = $"Donanım: CPU %{stats.CpuPercent:0} | GPU %{stats.GpuPercent:0}{gpuTmp}";
                break;

            case OledDisplayMode.PixelStudioAndGallery:
                rawFrame = RenderGalleryOrStudio(settings, media, now, dt, out activeSummary);
                break;

            default:
                rawFrame = RenderClockScreen(settings, now);
                activeSummary = "Saat";
                break;
        }

        return ApplyPostProtection(rawFrame, settings, burnInGuard);
    }

    private static OledBitmap ApplyPostProtection(OledBitmap rawFrame, AppSettings settings, BurnInGuard burnInGuard)
    {
        if (settings.LimitBrightWhiteBlocks && rawFrame.LitRatio() > 0.48)
            rawFrame.ApplyCheckerboardLimiter();

        var (shiftX, shiftY) = burnInGuard.GetCurrentPixelOffset(settings.PixelShift);
        return rawFrame.Shifted(shiftX, shiftY);
    }

    private OledBitmap RenderSmartFallback(
        AppSettings settings,
        SystemStatsService stats,
        MediaTrackInfo? media,
        DateTime now,
        double dt,
        out string summary)
    {
        switch (settings.SmartIdleFallback)
        {
            case OledDisplayMode.HardwareMonitor:
                stats.SampleIfDue();
                summary = "Akıllı Bekleme: Donanım HUD";
                return RenderHardwareScreen(settings, stats, now);

            case OledDisplayMode.PixelStudioAndGallery:
                return RenderGalleryOrStudio(settings, media, now, dt, out summary);

            case OledDisplayMode.AudioVisualizer:
                summary = "Akıllı Bekleme: Saat (Ses Bekleniyor)";
                return RenderClockScreen(settings, now);

            default:
                summary = "Akıllı Bekleme: Saat & Takvim";
                return RenderClockScreen(settings, now);
        }
    }

    private OledBitmap RenderPixelSweeperFrame(double dt)
    {
        var canvas = new OledBitmap();
        _sweeperPos += dt * 48.0;
        if (_sweeperPos > 180.0)
            _sweeperPos = 0;

        // 0..132: gentle 4px moving vertical beam; 132..180: pure black rest phase
        if (_sweeperPos < 132.0)
        {
            int bx = (int)_sweeperPos - 4;
            for (int y = 0; y < OledBitmap.ScreenHeight; y++)
            {
                for (int dx = 0; dx < 4; dx++)
                {
                    // Soft checkerboard edge, solid center
                    bool on = (dx is 1 or 2) || (((bx + dx + y) & 1) == 0);
                    if (on) canvas.SetPixel(bx + dx, y, true);
                }
            }
        }
        return canvas;
    }

    #region Media & Audio Visualizer Screens

    private OledBitmap RenderMediaScreen(MediaTrackInfo media, bool hybridSpectrum, DateTime now, double dt)
    {
        var canvas = new OledBitmap();

        string trackKey = $"{media.SourceBadge}|{media.Title}|{media.Artist}";
        if (trackKey != _lastTrackKey)
        {
            _lastTrackKey = trackKey;
            _titleScrollPx = 0;
            _artistScrollPx = 0;
        }

        // Top Header: Crisp pixel-art icon + razor-sharp 5x7 pixel font badge + 5x7 clock
        if (string.Equals(media.SourceCategoryId, "Spotify", StringComparison.OrdinalIgnoreCase))
            PixelFont5x7.DrawSpotifyWavesIcon(canvas, 3, 2);
        else
            DrawLiveMiniEq(canvas, 3, 2);

        PixelFont5x7.DrawText(canvas, media.SourceBadge, 16, 3, scale: 1);

        string clkStr = now.ToString("HH:mm");
        int clkW = PixelFont5x7.MeasureWidth(clkStr, scale: 1);
        PixelFont5x7.DrawText(canvas, clkStr, OledBitmap.ScreenWidth - clkW - 3, 3, scale: 1);

        // Subtle sparse dotted separator (OLED burn-in friendly)
        for (int x = 3; x < 125; x += 3)
            canvas.SetPixel(x, 13, true);

        // Song Title (crisp 14px bold)
        var titleBmp = GetCachedText(media.Title, "Segoe UI", 13.5f, FontStyle.Bold);
        BlitCenteredOrScrolling(canvas, titleBmp, y: 16, ref _titleScrollPx, speedPxPerSec: 23.0, dt);

        // Artist (clean 11px Tahoma)
        string artist = string.IsNullOrWhiteSpace(media.Artist) ? "Çalıyor..." : media.Artist;
        var artistBmp = GetCachedText(artist, "Segoe UI", 11f, FontStyle.Regular);
        BlitCenteredOrScrolling(canvas, artistBmp, y: 33, ref _artistScrollPx, speedPxPerSec: 17.0, dt);

        // Bottom Area: Hybrid Spectrum OR Crisp Pixel-Font Timeline
        if (hybridSpectrum || media.Duration.TotalSeconds <= 1)
        {
            for (int b = 0; b < WasapiAudioAnalyzer.BandCount; b++)
            {
                int bx = 5 + b * 7 + (b / 4);
                int bh = 1 + (int)Math.Round(_bands[b] * 13.0);
                bh = Math.Clamp(bh, 1, 13);
                canvas.FillRect(bx, 62 - bh, 5, bh, true);

                int peakH = 1 + (int)Math.Round(_peaks[b] * 13.0);
                if (peakH > bh)
                    canvas.DrawHLine(bx, Math.Max(49, 62 - peakH), 5, true);
            }
        }
        else
        {
            double ratio = Math.Clamp(media.Position.TotalSeconds / media.Duration.TotalSeconds, 0.0, 1.0);
            string posStr = FormatMmSs(media.Position);
            string durStr = FormatMmSs(media.Duration);

            int posW = PixelFont5x7.MeasureWidth(posStr, 1);
            int durW = PixelFont5x7.MeasureWidth(durStr, 1);

            PixelFont5x7.DrawText(canvas, posStr, 2, 53, scale: 1);
            PixelFont5x7.DrawText(canvas, durStr, OledBitmap.ScreenWidth - durW - 2, 53, scale: 1);

            int barX = posW + 6;
            int barW = OledBitmap.ScreenWidth - barX - durW - 8;
            if (barW > 12)
                canvas.DrawProgressBar(barX, 54, barW, 5, ratio);
        }

        return canvas;
    }

    private OledBitmap RenderVisualizerScreen(VisualizerStyle style, MediaTrackInfo? media, DateTime now, double dt)
    {
        var canvas = new OledBitmap();

        switch (style)
        {
            case VisualizerStyle.SpectrumBarsPeak:
            {
                PixelFont5x7.DrawText(canvas, "SPEKTRUM", 4, 2, scale: 1);
                string clkStr = now.ToString("HH:mm:ss");
                int clkW = PixelFont5x7.MeasureWidth(clkStr, 1);
                PixelFont5x7.DrawText(canvas, clkStr, 124 - clkW, 2, scale: 1);

                for (int b = 0; b < WasapiAudioAnalyzer.BandCount; b++)
                {
                    int bx = 4 + b * 7 + (b >= 8 ? 4 : 0);
                    int maxH = 47;
                    int bh = (int)Math.Round(_bands[b] * maxH);
                    for (int y = 0; y < bh; y += 3)
                    {
                        int segH = Math.Min(2, bh - y);
                        canvas.FillRect(bx, 62 - y - segH + 1, 6, segH, true);
                    }

                    int peakY = 62 - (int)Math.Round(_peaks[b] * maxH);
                    if (peakY < 61)
                        canvas.DrawHLine(bx, Math.Max(13, peakY), 6, true);
                }
                break;
            }

            case VisualizerStyle.MirrorWave:
            {
                string clkStr = now.ToString("HH:mm");
                int clkW = PixelFont5x7.MeasureWidth(clkStr, 1);
                PixelFont5x7.DrawText(canvas, clkStr, (128 - clkW) / 2, 2, scale: 1);

                int midY = 37;
                for (int i = 0; i < 32; i++)
                {
                    int bandIdx = i < 16 ? (15 - i) : (i - 16);
                    float val = _bands[bandIdx];
                    int halfH = 1 + (int)Math.Round(val * 23.0);
                    int x = 4 + i * 3 + (i / 2);
                    if (x >= 125) break;
                    canvas.FillRect(x, midY - halfH, 2, halfH * 2, true);
                }
                break;
            }

            case VisualizerStyle.Oscilloscope:
            {
                string lbl = media is { IsPlaying: true } ? media.SourceBadge : "DALGA FORMU";
                PixelFont5x7.DrawText(canvas, lbl, 4, 2, scale: 1);
                string clkStr = now.ToString("HH:mm:ss");
                int clkW = PixelFont5x7.MeasureWidth(clkStr, 1);
                PixelFont5x7.DrawText(canvas, clkStr, 124 - clkW, 2, scale: 1);

                int prevX = 0, prevY = 38;
                for (int i = 0; i < WasapiAudioAnalyzer.WaveformPoints; i++)
                {
                    int x = i * 2;
                    int y = Math.Clamp(38 - (int)Math.Round(_wave[i] * 22.0), 13, 62);
                    if (i > 0)
                        canvas.DrawLine(prevX, prevY, x, y, true, 1);
                    prevX = x;
                    prevY = y;
                }
                break;
            }

            case VisualizerStyle.HybridMediaSpectrum:
            {
                string topTitle = media is { IsPlaying: true } && !string.IsNullOrWhiteSpace(media.Title)
                    ? $"{media.Title} — {media.Artist}".Trim(' ', '—')
                    : $"SES SPEKTRUMU • {now:HH:mm}";
                var titleBmp = GetCachedText(topTitle, "Segoe UI", 12.5f, FontStyle.Bold);
                BlitCenteredOrScrolling(canvas, titleBmp, y: 1, ref _titleScrollPx, 22.0, dt);

                for (int x = 3; x < 125; x += 3)
                    canvas.SetPixel(x, 18, true);

                for (int b = 0; b < WasapiAudioAnalyzer.BandCount; b++)
                {
                    int bx = 4 + b * 7 + (b >= 8 ? 4 : 0);
                    int bh = 2 + (int)Math.Round(_bands[b] * 40.0);
                    canvas.FillRect(bx, 62 - bh, 6, bh, true);
                }
                break;
            }
        }

        return canvas;
    }

    private void DrawLiveMiniEq(OledBitmap canvas, int x, int y)
    {
        int[] sampleBands = { 2, 7, 12 };
        for (int i = 0; i < 3; i++)
        {
            float v = _bands[sampleBands[i]];
            int h = v > 0.03f
                ? Math.Clamp(2 + (int)Math.Round(v * 8.0), 2, 9)
                : 3 + (int)Math.Round((Math.Sin(_animPhase * 1.4 + i * 1.6) + 1.0) * 2.5);
            canvas.FillRect(x + i * 3, y + (9 - h), 2, h, true);
        }
    }

    #endregion

    #region Clock Screens

    private OledBitmap RenderClockScreen(AppSettings settings, DateTime now)
    {
        return settings.ClockStyle switch
        {
            ClockVisualStyle.MinimalZen => RenderMinimalZenClock(now),
            ClockVisualStyle.CyberHud => RenderCyberHudClock(settings, now),
            _ => RenderModernLargeClock(settings, now)
        };
    }

    private OledBitmap RenderModernLargeClock(AppSettings settings, DateTime now)
    {
        var canvas = new OledBitmap();
        bool colonOn = (now.Millisecond < 550) || !settings.ClockShowSeconds;
        string hhmm = colonOn ? now.ToString("HH:mm") : now.ToString("HH mm");

        if (settings.ClockShowSeconds)
        {
            var mainBmp = GetCachedText(hhmm, "Consolas", 26f, FontStyle.Bold);
            var secBmp = GetCachedText($":{now:ss}", "Consolas", 14f, FontStyle.Bold);
            int totalW = mainBmp.Width + secBmp.Width + 1;
            int startX = (OledBitmap.ScreenWidth - totalW) / 2;
            int mainY = settings.ClockShowDate ? 8 : 16;

            canvas.Blit(mainBmp, startX, mainY);
            canvas.Blit(secBmp, startX + mainBmp.Width + 1, mainY + mainBmp.Height - secBmp.Height - 2);
        }
        else
        {
            var mainBmp = GetCachedText(hhmm, "Consolas", 30f, FontStyle.Bold);
            int startX = (OledBitmap.ScreenWidth - mainBmp.Width) / 2;
            int mainY = settings.ClockShowDate ? 6 : 15;
            canvas.Blit(mainBmp, startX, mainY);
        }

        if (settings.ClockShowDate)
        {
            string dateText = now.ToString("dd MMM dddd", TrCulture).ToUpper(TrCulture);
            var dateBmp = GetCachedText(dateText, "Segoe UI", 10.5f, FontStyle.Regular);
            canvas.Blit(dateBmp, (OledBitmap.ScreenWidth - dateBmp.Width) / 2, 43);
        }

        int pulseX = 10 + (int)Math.Round(((now.Second * 1000 + now.Millisecond) / 60000.0) * 102);
        for (int x = 10; x < 118; x += 4)
            canvas.SetPixel(x, 59, true);
        canvas.FillRect(pulseX, 58, 5, 3, true);

        return canvas;
    }

    private OledBitmap RenderMinimalZenClock(DateTime now)
    {
        var canvas = new OledBitmap();
        // Ultra OLED-safe floating clock (~3% lit pixels, drifts gently across screen every minute)
        var clk = GetCachedText(now.ToString("HH:mm"), "Consolas", 20f, FontStyle.Regular);
        double driftAngle = (now.Minute + now.Second / 60.0) * (Math.PI * 2.0 / 15.0);
        int cx = (OledBitmap.ScreenWidth - clk.Width) / 2 + (int)Math.Round(Math.Cos(driftAngle) * 14);
        int cy = (OledBitmap.ScreenHeight - clk.Height) / 2 + (int)Math.Round(Math.Sin(driftAngle) * 10);
        canvas.Blit(clk, cx, cy);
        return canvas;
    }

    private OledBitmap RenderCyberHudClock(AppSettings settings, DateTime now)
    {
        var canvas = new OledBitmap();

        // Sci-fi corner brackets
        canvas.DrawHLine(2, 2, 14, true); canvas.DrawVLine(2, 2, 10, true);
        canvas.DrawHLine(112, 2, 14, true); canvas.DrawVLine(125, 2, 10, true);
        canvas.DrawHLine(2, 61, 14, true); canvas.DrawVLine(2, 52, 10, true);
        canvas.DrawHLine(112, 61, 14, true); canvas.DrawVLine(125, 52, 10, true);

        var topTag = GetCachedText("SYS // NOVA.PRO", "Consolas", 8.5f, FontStyle.Bold);
        canvas.Blit(topTag, (128 - topTag.Width) / 2, 3);

        var timeBmp = GetCachedText(now.ToString("HH:mm:ss"), "Consolas", 21f, FontStyle.Bold);
        canvas.Blit(timeBmp, (128 - timeBmp.Width) / 2, 16);

        if (settings.ClockShowDate)
        {
            string dtStr = now.ToString("dd.MM.yyyy • ddd", TrCulture).ToUpper(TrCulture);
            var dBmp = GetCachedText(dtStr, "Consolas", 9.5f, FontStyle.Regular);
            canvas.Blit(dBmp, (128 - dBmp.Width) / 2, 43);
        }

        int scanX = 18 + ((int)(_animPhase * 12) % 88);
        canvas.DrawHLine(scanX, 57, 8, true);

        return canvas;
    }

    #endregion

    #region Hardware Monitor Screens

    private OledBitmap RenderHardwareScreen(AppSettings settings, SystemStatsService stats, DateTime now)
    {
        var canvas = new OledBitmap();

        switch (settings.HardwareStyle)
        {
            case HardwareHudStyle.QuadGrid:
            {
                // Style 1: BIG Dual Gamer Columns (Left = CPU + RAM, Right = GPU + Temp) - 100% crisp PixelFont5x7!
                PixelFont5x7.DrawText(canvas, "CPU", 4, 3, scale: 1);
                if (stats.CpuTempC.HasValue)
                {
                    string ct = $"{stats.CpuTempC:0}°";
                    PixelFont5x7.DrawText(canvas, ct, 58 - PixelFont5x7.MeasureWidth(ct, 1), 3, scale: 1);
                }

                string cpuBig = $"{stats.CpuPercent:0}%";
                int cpuBigW = PixelFont5x7.MeasureWidth(cpuBig, scale: 2);
                PixelFont5x7.DrawText(canvas, cpuBig, Math.Max(3, (60 - cpuBigW) / 2), 16, scale: 2);

                DrawSegmentedBar(canvas, 4, 36, 54, 6, stats.CpuPercent / 100.0);
                PixelFont5x7.DrawText(canvas, $"RAM {stats.RamPercent:0}%", 4, 51, scale: 1);

                // Center dotted vertical divider
                for (int y = 3; y < 61; y += 3)
                    canvas.SetPixel(63, y, true);

                // Right Column: GPU + Temp + Giant %
                PixelFont5x7.DrawText(canvas, "GPU", 68, 3, scale: 1);
                if (stats.GpuTempC.HasValue)
                {
                    string gt = $"{stats.GpuTempC:0}°C";
                    PixelFont5x7.DrawText(canvas, gt, 125 - PixelFont5x7.MeasureWidth(gt, 1), 3, scale: 1);
                }

                string gpuBig = $"{stats.GpuPercent:0}%";
                int gpuBigW = PixelFont5x7.MeasureWidth(gpuBig, scale: 2);
                PixelFont5x7.DrawText(canvas, gpuBig, 66 + Math.Max(2, (60 - gpuBigW) / 2), 16, scale: 2);

                DrawSegmentedBar(canvas, 68, 36, 56, 6, stats.GpuPercent / 100.0);
                string clkStr = now.ToString("HH:mm");
                PixelFont5x7.DrawText(canvas, clkStr, 68, 51, scale: 1);
                break;
            }

            case HardwareHudStyle.GamerCpuGpuTemp:
            {
                // Style 2: Auto-Cycling GIANT Full-Screen Cards (rotates every 4s — zero static pixels, readable from 2m!)
                int page = (now.Second / 4) % 3;
                if (page == 0)
                {
                    PixelFont5x7.DrawText(canvas, "EKRAN KARTI (GPU)", 4, 3, scale: 1);
                    string mainStr = stats.GpuTempC.HasValue
                        ? $"{stats.GpuTempC:0}°C  {stats.GpuPercent:0}%"
                        : $"GPU {stats.GpuPercent:0}%";
                    int w = PixelFont5x7.MeasureWidth(mainStr, scale: 2);
                    PixelFont5x7.DrawText(canvas, mainStr, Math.Max(2, (128 - w) / 2), 20, scale: 2);
                    DrawSegmentedBar(canvas, 8, 46, 112, 8, stats.GpuPercent / 100.0);
                }
                else if (page == 1)
                {
                    PixelFont5x7.DrawText(canvas, "İŞLEMCİ & BELLEK", 4, 3, scale: 1);
                    string cpuStr = $"CPU {stats.CpuPercent:0}%";
                    int w = PixelFont5x7.MeasureWidth(cpuStr, scale: 2);
                    PixelFont5x7.DrawText(canvas, cpuStr, (128 - w) / 2, 18, scale: 2);

                    string ramStr = $"RAM {stats.RamUsedGb:0.0}/{stats.RamTotalGb:0}GB ({stats.RamPercent:0}%)";
                    int rw = PixelFont5x7.MeasureWidth(ramStr, scale: 1);
                    PixelFont5x7.DrawText(canvas, ramStr, Math.Max(2, (128 - rw) / 2), 46, scale: 1);
                }
                else
                {
                    PixelFont5x7.DrawText(canvas, "CANLI AĞ HIZI", 4, 3, scale: 1);
                    string dlStr = $"↓{SystemStatsService.FormatSpeedShort(stats.NetDownKbps).ToUpperInvariant()}";
                    int w = PixelFont5x7.MeasureWidth(dlStr, scale: 2);
                    PixelFont5x7.DrawText(canvas, dlStr, Math.Max(2, (128 - w) / 2), 18, scale: 2);

                    string ulStr = $"YÜKLEME ↑{SystemStatsService.FormatSpeedShort(stats.NetUpKbps).ToUpperInvariant()}";
                    int uw = PixelFont5x7.MeasureWidth(ulStr, scale: 1);
                    PixelFont5x7.DrawText(canvas, ulStr, Math.Max(2, (128 - uw) / 2), 46, scale: 1);
                }

                // 3 page indicator dots at bottom right
                for (int d = 0; d < 3; d++)
                    canvas.FillRect(110 + d * 5, 3, d == page ? 3 : 1, 2, true);
                break;
            }

            case HardwareHudStyle.NetworkAndSystem:
            {
                // Style 3: Crisp 3-Row Spacious Hardware List
                DrawCrispMetricRow(canvas, y: 5, label: "CPU", valueText: $"{stats.CpuPercent:0}%", ratio: stats.CpuPercent / 100.0);

                string gpuVal = stats.GpuTempC.HasValue ? $"{stats.GpuTempC:0}°" : $"{stats.GpuPercent:0}%";
                DrawCrispMetricRow(canvas, y: 26, label: "GPU", valueText: gpuVal, ratio: stats.GpuPercent / 100.0);

                DrawCrispMetricRow(canvas, y: 47, label: "RAM", valueText: $"{stats.RamPercent:0}%", ratio: stats.RamPercent / 100.0);
                break;
            }
        }

        return canvas;
    }

    private static void DrawCrispMetricRow(OledBitmap canvas, int y, string label, string valueText, double ratio)
    {
        PixelFont5x7.DrawText(canvas, label, 3, y + 1, scale: 1);
        DrawSegmentedBar(canvas, 26, y + 1, 68, 7, ratio);
        int vw = PixelFont5x7.MeasureWidth(valueText, 1);
        PixelFont5x7.DrawText(canvas, valueText, 125 - vw, y + 1, scale: 1);
    }

    private static void DrawSegmentedBar(OledBitmap canvas, int x, int y, int w, int h, double ratio)
    {
        ratio = Math.Clamp(ratio, 0.0, 1.0);
        canvas.DrawRect(x, y, w, h, true);
        int innerW = Math.Max(0, w - 4);
        int litW = (int)Math.Round(innerW * ratio);
        for (int dx = 0; dx < litW; dx += 3)
        {
            int seg = Math.Min(2, litW - dx);
            canvas.FillRect(x + 2 + dx, y + 2, seg, Math.Max(1, h - 4), true);
        }
    }

    #endregion

    #region Gallery Presets, Pixel Studio & External GIFs

    private OledBitmap RenderGalleryOrStudio(AppSettings settings, MediaTrackInfo? media, DateTime now, double dt, out string summary)
    {
        switch (settings.ActiveGalleryKind)
        {
            case GallerySourceKind.PixelStudioProject:
                summary = $"Piksel Stüdyosu: {StudioProject.Title} ({StudioProject.Frames.Count} kare)";
                return StudioProject.GetLivePlaybackFrame();

            case GallerySourceKind.ExternalImageOrGif:
                var loaded = _animLoader.GetCurrentFrame(
                    settings.CustomMediaPath,
                    settings.ImageThreshold,
                    settings.ImageDither,
                    settings.ImageInvert,
                    settings.ImageStretch);
                if (loaded is not null)
                {
                    string fn = System.IO.Path.GetFileName(settings.CustomMediaPath) ?? "Görsel";
                    summary = _animLoader.FrameCount > 1
                        ? $"GIF Animasyon: {fn} ({_animLoader.FrameCount} kare)"
                        : $"Görsel: {fn}";
                    return loaded.Clone();
                }
                break;
        }

        return RenderBuiltInPreset(settings.BuiltInPreset, media, now, dt, out summary);
    }

    private OledBitmap RenderBuiltInPreset(string presetId, MediaTrackInfo? media, DateTime now, double dt, out string summary)
    {
        switch (presetId)
        {
            case "CyberHud":
                summary = "Galeri: Siber Komuta HUD";
                return RenderCyberHudClock(new AppSettings { ClockShowDate = true }, now);

            case "RetroCassette":
                summary = "Galeri: Retro Kaset Çalar";
                return RenderRetroCassettePreset(media, now);

            case "StarWarp":
                summary = "Galeri: Yıldız Geçidi (3B Warp)";
                return RenderStarWarpPreset(now, dt);

            case "MatrixRain":
                summary = "Galeri: Dijital Piksel Yağmuru";
                return RenderMatrixRainPreset(now);

            case "MinimalZen":
                summary = "Galeri: Minimal Gece Saati";
                return RenderMinimalZenClock(now);

            default:
                summary = "Galeri: Alfa Romeo 147 • Cuore Sportivo";
                return RenderAlfaRomeoPreset(now);
        }
    }

    private OledBitmap RenderAlfaRomeoPreset(DateTime now)
    {
        var canvas = new OledBitmap();
        var title = GetCachedText("ALFA ROMEO 147", "Segoe UI", 10.5f, FontStyle.Bold);
        canvas.Blit(title, 4, 2);

        var clk = GetCachedText(now.ToString("HH:mm"), "Consolas", 10f, FontStyle.Regular);
        canvas.Blit(clk, OledBitmap.ScreenWidth - clk.Width - 4, 2);

        int cx = 64, topY = 17, botY = 46;
        canvas.DrawHLine(cx - 14, topY, 29, true);
        canvas.DrawHLine(cx - 13, topY + 1, 27, true);

        for (int dy = 0; dy <= (botY - topY); dy++)
        {
            int halfW = (int)Math.Round(14.0 * (1.0 - (dy / (double)(botY - topY))));
            canvas.SetPixel(cx - halfW, topY + dy, true);
            canvas.SetPixel(cx - halfW + 1, topY + dy, true);
            canvas.SetPixel(cx + halfW, topY + dy, true);
            canvas.SetPixel(cx + halfW - 1, topY + dy, true);

            if (dy > 4 && dy < 25 && dy % 4 == 0 && halfW > 3)
                canvas.DrawHLine(cx - halfW + 3, topY + dy, (halfW - 3) * 2 + 1, true);
        }

        int animStep = ((int)(_animPhase * 2.5)) % 18;
        for (int row = 0; row < 3; row++)
        {
            int ly = 23 + row * 7;
            int offset = (animStep + row * 5) % 18;
            canvas.DrawHLine(6 + offset, ly, 16, true);
            canvas.DrawHLine(106 - offset, ly, 16, true);
        }

        var motto = GetCachedText("CUORE SPORTIVO", "Segoe UI", 9.5f, FontStyle.Bold);
        canvas.Blit(motto, (OledBitmap.ScreenWidth - motto.Width) / 2, 50);
        return canvas;
    }

    private OledBitmap RenderRetroCassettePreset(MediaTrackInfo? media, DateTime now)
    {
        var canvas = new OledBitmap();
        canvas.DrawRect(8, 4, 112, 56, true);
        canvas.DrawHLine(14, 16, 100, true);

        string label = media is { IsPlaying: true } && !string.IsNullOrWhiteSpace(media.Title)
            ? media.Title
            : $"NOVA TAPE • {now:HH:mm}";
        if (label.Length > 18) label = label[..18];
        var lblBmp = GetCachedText(label, "Consolas", 9f, FontStyle.Bold);
        canvas.Blit(lblBmp, (128 - lblBmp.Width) / 2, 5);

        // Two rotating cassette reels
        canvas.DrawRect(24, 21, 80, 24, true);
        DrawSpinningReel(canvas, 40, 33, 8, _animPhase);
        DrawSpinningReel(canvas, 88, 33, 8, _animPhase);

        // Tape bridge window
        canvas.DrawRect(53, 28, 22, 10, true);

        // Bottom trapezoid head opening
        canvas.DrawLine(26, 59, 34, 49, true);
        canvas.DrawHLine(34, 49, 60, true);
        canvas.DrawLine(94, 49, 102, 59, true);
        return canvas;
    }

    private static void DrawSpinningReel(OledBitmap canvas, int cx, int cy, int r, double phase)
    {
        canvas.DrawCircle(cx, cy, r, filled: false, on: true);
        canvas.DrawCircle(cx, cy, 2, filled: true, on: true);
        for (int s = 0; s < 3; s++)
        {
            double ang = phase * 0.9 + s * (Math.PI * 2.0 / 3.0);
            int sx = cx + (int)Math.Round(Math.Cos(ang) * (r - 1));
            int sy = cy + (int)Math.Round(Math.Sin(ang) * (r - 1));
            canvas.DrawLine(cx, cy, sx, sy, true);
        }
    }

    private OledBitmap RenderStarWarpPreset(DateTime now, double dt)
    {
        var canvas = new OledBitmap();
        for (int i = 0; i < _stars.Length; i++)
        {
            var (ang, dist, spd) = _stars[i];
            dist += spd * dt;
            if (dist > 68.0) dist = 2.0 + (i % 5);
            _stars[i] = (ang, dist, spd);

            int x = 64 + (int)Math.Round(Math.Cos(ang) * dist);
            int y = 32 + (int)Math.Round(Math.Sin(ang) * dist * 0.55);
            canvas.SetPixel(x, y, true);
            if (dist > 28)
            {
                int tx = 64 + (int)Math.Round(Math.Cos(ang) * (dist - 3));
                int ty = 32 + (int)Math.Round(Math.Sin(ang) * (dist - 3) * 0.55);
                canvas.DrawLine(tx, ty, x, y, true);
            }
        }

        var clk = GetCachedText(now.ToString("HH:mm"), "Consolas", 12f, FontStyle.Bold);
        int bx = (128 - clk.Width) / 2 - 3;
        canvas.FillRect(bx, 24, clk.Width + 6, clk.Height + 2, false);
        canvas.Blit(clk, bx + 3, 25);
        return canvas;
    }

    private OledBitmap RenderMatrixRainPreset(DateTime now)
    {
        var canvas = new OledBitmap();
        if ((DateTime.UtcNow - _lastMatrixStepUtc).TotalMilliseconds >= 65)
        {
            _lastMatrixStepUtc = DateTime.UtcNow;
            for (int c = 0; c < _matrixDropsY.Length; c++)
            {
                _matrixDropsY[c] += _matrixSpeeds[c];
                if (_matrixDropsY[c] > 74)
                    _matrixDropsY[c] = -((c * 7) % 24);
            }
        }

        for (int c = 0; c < _matrixDropsY.Length; c++)
        {
            int x = c * 4 + 1;
            int headY = _matrixDropsY[c];
            canvas.FillRect(x, headY, 2, 2, true);
            canvas.SetPixel(x, headY - 3, true);
            canvas.SetPixel(x + 1, headY - 6, true);
            canvas.SetPixel(x, headY - 10, true);
        }

        var clk = GetCachedText(now.ToString("HH:mm:ss"), "Consolas", 13f, FontStyle.Bold);
        int boxW = clk.Width + 10;
        int boxH = clk.Height + 6;
        int boxX = (128 - boxW) / 2;
        int boxY = (64 - boxH) / 2;
        canvas.FillRect(boxX, boxY, boxW, boxH, false);
        canvas.DrawRect(boxX, boxY, boxW, boxH, true);
        canvas.Blit(clk, boxX + 5, boxY + 3);
        return canvas;
    }

    #endregion

    private void BlitCenteredOrScrolling(
        OledBitmap canvas,
        OledBitmap textBmp,
        int y,
        ref double scrollOffset,
        double speedPxPerSec,
        double dt)
    {
        const int margin = 4;
        int availW = OledBitmap.ScreenWidth - margin * 2;

        if (textBmp.Width <= availW)
        {
            canvas.Blit(textBmp, (OledBitmap.ScreenWidth - textBmp.Width) / 2, y);
            return;
        }

        int loopSpan = textBmp.Width + 32;
        scrollOffset += speedPxPerSec * dt;
        if (scrollOffset >= loopSpan)
            scrollOffset -= loopSpan;

        int x1 = margin - (int)Math.Round(scrollOffset);
        int x2 = x1 + loopSpan;

        canvas.Blit(textBmp, x1, y);
        canvas.Blit(textBmp, x2, y);

        canvas.FillRect(0, y, 3, textBmp.Height, false);
        canvas.FillRect(OledBitmap.ScreenWidth - 3, y, 3, textBmp.Height, false);
    }

    private OledBitmap GetCachedText(string text, string font, float sizePx, FontStyle style)
    {
        string key = $"{font}|{sizePx}|{style}|{text}";
        if (_textCache.TryGetValue(key, out var entry))
            return entry.Bmp;

        var rendered = OledBitmap.RenderTextBitmap(text, font, sizePx, style);
        _textCache[key] = (rendered, DateTime.UtcNow);
        return rendered;
    }

    private void PruneTextCacheIfNeeded()
    {
        if (_textCache.Count <= 180) return;
        var cutoff = DateTime.UtcNow.AddMinutes(-2);
        var stale = _textCache.Where(kv => kv.Value.CreatedUtc < cutoff).Select(kv => kv.Key).ToList();
        foreach (var k in stale)
            _textCache.Remove(k);
        if (_textCache.Count > 220)
            _textCache.Clear();
    }

    private static string FormatMmSs(TimeSpan ts)
    {
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}";
        return $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
