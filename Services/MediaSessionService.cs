using NovaOledStudio.Models;
using Windows.Media.Control;

namespace NovaOledStudio.Services;

public sealed record MediaTrackInfo(
    string SourceCategoryId,
    string SourceBadge,
    string Title,
    string Artist,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration);

public sealed class MediaSessionService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private DateTime _lastRefreshUtc = DateTime.MinValue;
    private MediaTrackInfo? _cached;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<MediaTrackInfo?> GetPrioritizedMediaAsync(
        IReadOnlyList<MediaSourcePriorityItem> priorities,
        WasapiAudioAnalyzer audioAnalyzer)
    {
        if ((DateTime.UtcNow - _lastRefreshUtc).TotalMilliseconds < 450)
            return _cached;

        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
            return _cached;

        var prioSnapshot = priorities.ToArray();
        return await Task.Run(async () =>
        {
            try
            {
                var candidates = new List<MediaTrackInfo>();

                // 1. Check active WASAPI audio sessions for Soundpad (since Soundpad rarely registers a GSMTC session)
                var activeAudioProcs = audioAnalyzer.GetActiveAudioProcesses();
                var soundpadProc = activeAudioProcs.FirstOrDefault(p =>
                    p.ProcessName.Contains("soundpad", StringComparison.OrdinalIgnoreCase) &&
                    p.PeakLevel > 0.008f);

                if (soundpadProc is not null)
                {
                    string clipTitle = ExtractSoundpadClipTitle(soundpadProc.WindowTitle);
                    candidates.Add(new MediaTrackInfo(
                        SourceCategoryId: "Soundpad",
                        SourceBadge: "SOUNDPAD",
                        Title: clipTitle,
                        Artist: "Instant Sound Effect",
                        IsPlaying: true,
                        Position: TimeSpan.Zero,
                        Duration: TimeSpan.Zero));
                }

                // 2. Collect all WinRT GSMTC media sessions (Spotify, YT Music, Apple Music, Browsers, VLC, etc.)
                _manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_manager is not null)
                {
                    var sessions = _manager.GetSessions();
                    if (sessions is not null)
                    {
                        foreach (var s in sessions)
                        {
                            try
                            {
                                var pb = s.GetPlaybackInfo();
                                bool isPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                                if (!isPlaying)
                                    continue;

                                var props = await s.TryGetMediaPropertiesAsync();
                                if (props is null || string.IsNullOrWhiteSpace(props.Title))
                                    continue;

                                string appId = s.SourceAppUserModelId ?? string.Empty;
                                var (catId, badge) = ClassifySession(appId, props.Title, props.AlbumTitle, activeAudioProcs);

                                var (pos, dur) = ReadTimeline(s, isPlaying);

                                candidates.Add(new MediaTrackInfo(
                                    SourceCategoryId: catId,
                                    SourceBadge: badge,
                                    Title: props.Title.Trim(),
                                    Artist: (props.Artist ?? string.Empty).Trim(),
                                    IsPlaying: true,
                                    Position: pos,
                                    Duration: dur));
                            }
                            catch { }
                        }
                    }
                }

                // 3. Pick highest-priority enabled candidate according to user's custom priority list
                MediaTrackInfo? chosen = null;
                foreach (var prio in prioSnapshot)
                {
                    if (!prio.Enabled)
                        continue;

                    var match = candidates.FirstOrDefault(c =>
                        string.Equals(c.SourceCategoryId, prio.Id, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        chosen = match;
                        break;
                    }
                }

                _cached = chosen;
                _lastRefreshUtc = DateTime.UtcNow;
                return _cached;
            }
            catch
            {
                _manager = null;
                return _cached;
            }
            finally
            {
                _gate.Release();
            }
        }).ConfigureAwait(false);
    }

    private static (string CategoryId, string Badge) ClassifySession(
        string appId,
        string? title,
        string? album,
        IReadOnlyList<ActiveAudioProcessInfo> activeAudioProcs)
    {
        string lower = appId.ToLowerInvariant();

        if (lower.Contains("soundpad"))
            return ("Soundpad", "SOUNDPAD");

        if (lower.Contains("spotify"))
            return ("Spotify", "SPOTIFY");

        if (lower.Contains("applemusic") || lower.Contains("itunes") || lower.Contains("appleinc"))
            return ("AppleMusic", "APPLE MUSIC");

        if (lower.Contains("youtubemusic") || lower.Contains("ytmdesktop") || lower.Contains("youtube-music") || lower.Contains("pear"))
            return ("YouTubeMusic", "YT MUSIC");

        // Browser detection: distinguish YouTube Music tab from generic browser video
        bool isBrowser = lower.Contains("chrome") || lower.Contains("msedge") || lower.Contains("firefox") ||
                         lower.Contains("brave") || lower.Contains("opera") || lower.Contains("vivaldi");
        if (isBrowser)
        {
            bool hasYtMusicWindow = activeAudioProcs.Any(p =>
                p.WindowTitle.Contains("YouTube Music", StringComparison.OrdinalIgnoreCase));
            if (hasYtMusicWindow ||
                (album is not null && album.Contains("YouTube Music", StringComparison.OrdinalIgnoreCase)))
            {
                return ("YouTubeMusic", "YT MUSIC");
            }

            bool hasYtWindow = activeAudioProcs.Any(p =>
                p.WindowTitle.Contains("YouTube", StringComparison.OrdinalIgnoreCase));
            if (hasYtWindow)
                return ("OtherMedia", "YOUTUBE");

            return ("OtherMedia", "BROWSER");
        }

        string cleanName = appId.Split('!', '\\', '/')[0].Replace(".exe", "", StringComparison.OrdinalIgnoreCase).ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(cleanName)) cleanName = "MEDIA";
        if (cleanName.Length > 11) cleanName = cleanName[..11];
        return ("OtherMedia", cleanName);
    }

    private static string ExtractSoundpadClipTitle(string windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
            return "Playing Sound Effect";

        // Soundpad window title often formats as "Soundpad - ClipName" or "Soundpad"
        int dashIdx = windowTitle.IndexOf('-');
        if (dashIdx >= 0 && dashIdx + 1 < windowTitle.Length)
        {
            string sub = windowTitle[(dashIdx + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(sub))
                return sub;
        }
        return "Soundpad Sound Effect";
    }

    private static (TimeSpan Pos, TimeSpan Dur) ReadTimeline(GlobalSystemMediaTransportControlsSession s, bool isPlaying)
    {
        try
        {
            var tl = s.GetTimelineProperties();
            if (tl is not null)
            {
                var dur = tl.EndTime - tl.StartTime;
                var pos = tl.Position - tl.StartTime;
                if (isPlaying && tl.LastUpdatedTime != default)
                {
                    var elapsed = DateTimeOffset.UtcNow - tl.LastUpdatedTime;
                    if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(10))
                        pos += elapsed;
                }
                if (dur > TimeSpan.Zero && pos > dur) pos = dur;
                if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
                return (pos, dur);
            }
        }
        catch { }
        return (TimeSpan.Zero, TimeSpan.Zero);
    }
}
