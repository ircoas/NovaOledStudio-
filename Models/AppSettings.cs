using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace NovaOledStudio.Models;

public enum OledDisplayMode
{
    SmartAuto = 0,          // Priority Media -> Fallback (Clock / Visualizer / Gallery)
    AudioVisualizer = 1,    // Full real-time WASAPI spectrum
    MediaOnly = 2,          // Priority Media, pitch black when nothing plays
    ClockAndCalendar = 3,   // Digital clock styles
    HardwareMonitor = 4,    // CPU, GPU Temp/Load, RAM, Network
    PixelStudioAndGallery = 5 // Custom pixel drawing, preset gallery, or GIF/image
}

public enum VisualizerStyle
{
    SpectrumBarsPeak = 0,   // 16-band bars with falling peak dots
    MirrorWave = 1,         // Symmetric center soundwave
    Oscilloscope = 2,       // Live waveform line + mini clock
    HybridMediaSpectrum = 3 // Track title on top + live spectrum bars at bottom
}

public enum ClockVisualStyle
{
    ModernLarge = 0,
    MinimalZen = 1,
    CyberHud = 2
}

public enum HardwareHudStyle
{
    QuadGrid = 0,           // CPU%, GPU% + °C, RAM%, Clock
    GamerCpuGpuTemp = 1,    // Big CPU & GPU Temp/Usage bars
    NetworkAndSystem = 2    // Download/Upload speed + CPU/RAM
}

public enum GallerySourceKind
{
    BuiltInPreset = 0,
    PixelStudioProject = 1,
    ExternalImageOrGif = 2
}

public enum PixelShiftLevel
{
    Off = 0,
    Low = 1,     // ±1 px
    Medium = 2,  // ±2 px
    High = 3     // ±3 px
}

public enum QuitScreenAction
{
    BlankScreen = 0,
    ReturnToStockUi = 1
}

public enum GameProfileAction
{
    HardwareMonitor = 0,
    AudioVisualizer = 1,
    BlankScreen = 2,
    ClockOnly = 3
}

public enum AppThemeStyle
{
    LiquidDark = 0,
    LiquidLight = 1,
    ClassicDark = 2,
    ClassicLight = 3
}

public sealed class MediaSourcePriorityItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public sealed class GameAutoProfileRule
{
    public string ProcessName { get; set; } = string.Empty; // e.g. "cs2"
    public string DisplayLabel { get; set; } = string.Empty; // e.g. "Counter-Strike 2"
    public GameProfileAction Action { get; set; } = GameProfileAction.HardwareMonitor;
    public bool Enabled { get; set; } = true;
}

public sealed class AppSettings
{
    public OledDisplayMode DisplayMode { get; set; } = OledDisplayMode.SmartAuto;
    public OledDisplayMode SmartIdleFallback { get; set; } = OledDisplayMode.ClockAndCalendar;

    // Media & Visualizer
    public List<MediaSourcePriorityItem> MediaPriorities { get; set; } = CreateDefaultMediaPriorities();
    public bool UseHybridSpectrumInMedia { get; set; } = true;
    public VisualizerStyle VisualizerStyle { get; set; } = VisualizerStyle.SpectrumBarsPeak;
    public double VisualizerGain { get; set; } = 1.6;
    public string PreferredAudioEndpointId { get; set; } = "Auto";

    // Clock
    public ClockVisualStyle ClockStyle { get; set; } = ClockVisualStyle.ModernLarge;
    public bool ClockShowSeconds { get; set; } = true;
    public bool ClockShowDate { get; set; } = true;

    // Hardware & Game Auto-Profiles
    public HardwareHudStyle HardwareStyle { get; set; } = HardwareHudStyle.QuadGrid;
    public bool EnableGameAutoProfiles { get; set; } = true;
    public List<GameAutoProfileRule> GameProfiles { get; set; } = CreateDefaultGameProfiles();

    // Gallery, GIF & Pixel Studio
    public GallerySourceKind ActiveGalleryKind { get; set; } = GallerySourceKind.BuiltInPreset;
    public string BuiltInPreset { get; set; } = "AlfaRomeo"; // AlfaRomeo, CyberHud, RetroCassette, StarWarp, MatrixRain, MinimalZen
    public string? CustomMediaPath { get; set; }
    public string? ActiveNovaOledFilePath { get; set; }
    public int ImageThreshold { get; set; } = 128;
    public bool ImageDither { get; set; } = true;
    public bool ImageInvert { get; set; } = false;
    public bool ImageStretch { get; set; } = false;

    // OLED Burn-in Protection & Hardware
    public int Brightness { get; set; } = 2; // 1..10
    public PixelShiftLevel PixelShift { get; set; } = PixelShiftLevel.Medium;
    public int IdleBlankMinutes { get; set; } = 3;
    public bool BlankOnSessionLock { get; set; } = true;
    public bool LimitBrightWhiteBlocks { get; set; } = true;
    public bool PeriodicRestEnabled { get; set; } = true; // 5s black rest every 30 min
    public bool AllowKnobNativeOverlay { get; set; } = true;
    public QuitScreenAction QuitAction { get; set; } = QuitScreenAction.BlankScreen;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool ShowPixelGridInPreview { get; set; } = true;
    public bool IsLightTheme { get; set; } = false;
    public AppThemeStyle ThemeStyle { get; set; } = AppThemeStyle.LiquidDark;
    public bool MigratedToLiquidGlassV2 { get; set; } = false;

    public static List<MediaSourcePriorityItem> CreateDefaultMediaPriorities() => new()
    {
        new() { Id = "Soundpad", Name = "Soundpad (Anlık Ses Efektleri)", Enabled = true },
        new() { Id = "Spotify", Name = "Spotify", Enabled = true },
        new() { Id = "YouTubeMusic", Name = "YouTube Music (Uygulama & Tarayıcı)", Enabled = true },
        new() { Id = "AppleMusic", Name = "Apple Music / iTunes", Enabled = true },
        new() { Id = "OtherMedia", Name = "Diğer Tarayıcı & Medya Oynatıcılar", Enabled = true }
    };

    public static List<GameAutoProfileRule> CreateDefaultGameProfiles() => new()
    {
        new() { ProcessName = "cs2", DisplayLabel = "Counter-Strike 2", Action = GameProfileAction.HardwareMonitor, Enabled = false },
        new() { ProcessName = "VALORANT-Win64-Shipping", DisplayLabel = "VALORANT", Action = GameProfileAction.HardwareMonitor, Enabled = false },
        new() { ProcessName = "League of Legends", DisplayLabel = "League of Legends", Action = GameProfileAction.HardwareMonitor, Enabled = false }
    };

    public void EnsureIntegrity()
    {
        var defaults = CreateDefaultMediaPriorities();
        if (MediaPriorities is null || MediaPriorities.Count == 0)
        {
            MediaPriorities = defaults;
        }
        else
        {
            foreach (var def in defaults)
            {
                if (!MediaPriorities.Any(m => string.Equals(m.Id, def.Id, StringComparison.OrdinalIgnoreCase)))
                    MediaPriorities.Add(def);
            }
        }

        GameProfiles ??= CreateDefaultGameProfiles();
        Brightness = Math.Clamp(Brightness, 1, 10);
        VisualizerGain = Math.Clamp(VisualizerGain, 0.4, 4.5);
        ImageThreshold = Math.Clamp(ImageThreshold, 15, 240);

        if (!MigratedToLiquidGlassV2)
        {
            ThemeStyle = AppThemeStyle.LiquidDark;
            MigratedToLiquidGlassV2 = true;
        }
    }

    public static string AppDataDirectory
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "NovaOledStudio");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded is not null)
                {
                    loaded.EnsureIntegrity();
                    return loaded;
                }
            }
        }
        catch { }

        var fresh = new AppSettings();
        fresh.EnsureIntegrity();
        return fresh;
    }

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch { }
    }

    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunValueName = "NovaOledStudio";

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: false);
            return key?.GetValue(AppRunValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            if (key is null) return;

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                    key.SetValue(AppRunValueName, $"\"{exePath}\" --minimized");
            }
            else
            {
                key.DeleteValue(AppRunValueName, throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
