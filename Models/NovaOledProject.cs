using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NovaOledStudio.Hardware;

namespace NovaOledStudio.Models;

public sealed class NovaOledProjectDto
{
    public string Format { get; set; } = "NovaOledStudio.v1";
    public string Title { get; set; } = "Yeni Tasarım";
    public string Author { get; set; } = "Topluluk";
    public int FrameDelayMs { get; set; } = 120;
    public List<string> FramesBase64 { get; set; } = new();
}

public sealed class NovaOledProject
{
    public string Title { get; set; } = "Yeni Piksel Tasarımı";
    public string Author { get; set; } = "Topluluk";
    public int FrameDelayMs { get; set; } = 120;
    public List<OledBitmap> Frames { get; } = new();

    [JsonIgnore]
    private int _playbackIndex;
    [JsonIgnore]
    private DateTime _lastStepUtc = DateTime.UtcNow;

    public NovaOledProject()
    {
        Frames.Add(CreateStarterWelcomeFrame());
    }

    private static OledBitmap CreateStarterWelcomeFrame()
    {
        var bmp = new OledBitmap();
        bmp.DrawRect(2, 2, 124, 60, true);
        var title = OledBitmap.RenderTextBitmap("NOVA STUDIO", "Segoe UI", 13f, FontStyle.Bold);
        var sub = OledBitmap.RenderTextBitmap("128x64 PİKSEL ÇİZİM", "Segoe UI", 9.5f, FontStyle.Regular);
        bmp.Blit(title, (128 - title.Width) / 2, 14);
        bmp.Blit(sub, (128 - sub.Width) / 2, 36);
        return bmp;
    }

    public OledBitmap GetLivePlaybackFrame()
    {
        if (Frames.Count == 0)
            return new OledBitmap();
        if (Frames.Count == 1)
            return Frames[0].Clone();

        int delay = Math.Clamp(FrameDelayMs, 35, 3000);
        if ((DateTime.UtcNow - _lastStepUtc).TotalMilliseconds >= delay)
        {
            _playbackIndex = (_playbackIndex + 1) % Frames.Count;
            _lastStepUtc = DateTime.UtcNow;
        }
        return Frames[_playbackIndex % Frames.Count].Clone();
    }

    public void SaveToFile(string path)
    {
        var dto = new NovaOledProjectDto
        {
            Title = string.IsNullOrWhiteSpace(Title) ? "Tasarım" : Title.Trim(),
            Author = string.IsNullOrWhiteSpace(Author) ? "Topluluk" : Author.Trim(),
            FrameDelayMs = Math.Clamp(FrameDelayMs, 35, 3000),
            FramesBase64 = Frames.Select(f => Convert.ToBase64String(f.ToRowMajorMsbBytes())).ToList()
        };

        string json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }

    public static NovaOledProject LoadFromFile(string path)
    {
        string json = File.ReadAllText(path);
        var dto = JsonSerializer.Deserialize<NovaOledProjectDto>(json)
                  ?? throw new InvalidDataException("Geçersiz .novaoled dosyası.");

        var proj = new NovaOledProject
        {
            Title = dto.Title ?? "Tasarım",
            Author = dto.Author ?? "Topluluk",
            FrameDelayMs = Math.Clamp(dto.FrameDelayMs, 35, 3000)
        };
        proj.Frames.Clear();

        if (dto.FramesBase64 is not null)
        {
            foreach (string b64 in dto.FramesBase64)
            {
                byte[] raw = Convert.FromBase64String(b64);
                proj.Frames.Add(OledBitmap.FromRowMajorMsbBytes(raw));
            }
        }

        if (proj.Frames.Count == 0)
            proj.Frames.Add(new OledBitmap());

        return proj;
    }

    public static string DefaultWorkspacePath =>
        Path.Combine(AppSettings.AppDataDirectory, "studio_workspace.novaoled");

    public static NovaOledProject LoadOrCreateWorkspace()
    {
        try
        {
            if (File.Exists(DefaultWorkspacePath))
                return LoadFromFile(DefaultWorkspacePath);
        }
        catch { }
        return new NovaOledProject();
    }

    public void SaveWorkspace()
    {
        try { SaveToFile(DefaultWorkspacePath); } catch { }
    }
}
