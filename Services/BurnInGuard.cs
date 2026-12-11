using System.Runtime.InteropServices;
using Microsoft.Win32;
using NovaOledStudio.Models;

namespace NovaOledStudio.Services;

public sealed class BurnInGuard : IDisposable
{
    private readonly List<(int X, int Y)> _orbitLow;
    private readonly List<(int X, int Y)> _orbitMed;
    private readonly List<(int X, int Y)> _orbitHigh;
    private int _orbitIndex;
    private DateTime _lastShiftUtc = DateTime.UtcNow;
    private DateTime _continuousActiveStartUtc = DateTime.UtcNow;
    private DateTime _restUntilUtc = DateTime.MinValue;
    private bool _isSessionLocked;

    private const double ShiftIntervalSeconds = 40.0;

    public bool IsSessionLocked => _isSessionLocked;

    public BurnInGuard()
    {
        _orbitLow = BuildPerimeterOrbit(1);
        _orbitMed = BuildPerimeterOrbit(2);
        _orbitHigh = BuildPerimeterOrbit(3);
        SystemEvents.SessionSwitch += OnSessionSwitch;
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
            _isSessionLocked = true;
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
            _isSessionLocked = false;
    }

    public TimeSpan GetUserIdleDuration()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;

        uint nowTicks = (uint)Environment.TickCount;
        uint elapsedMs = unchecked(nowTicks - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    public bool ShouldBlankForProtection(AppSettings settings, out string reason)
    {
        var now = DateTime.UtcNow;

        if (settings.BlankOnSessionLock && _isSessionLocked)
        {
            _continuousActiveStartUtc = now;
            reason = "Windows Kilitli (OLED Koruma Uykusu)";
            return true;
        }

        if (settings.IdleBlankMinutes > 0)
        {
            var idle = GetUserIdleDuration();
            if (idle >= TimeSpan.FromMinutes(settings.IdleBlankMinutes))
            {
                _continuousActiveStartUtc = now;
                reason = $"PC Boşta ({(int)idle.TotalMinutes} dk — OLED Uyku)";
                return true;
            }
        }

        if (settings.PeriodicRestEnabled)
        {
            if (now < _restUntilUtc)
            {
                reason = "Periyodik OLED Piksel Dinlendirme (5 sn)";
                return true;
            }

            if ((now - _continuousActiveStartUtc).TotalMinutes >= 30.0)
            {
                _restUntilUtc = now.AddSeconds(5);
                _continuousActiveStartUtc = _restUntilUtc;
                reason = "Periyodik OLED Piksel Dinlendirme (5 sn)";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    public (int ShiftX, int ShiftY) GetCurrentPixelOffset(PixelShiftLevel level)
    {
        if (level == PixelShiftLevel.Off)
            return (0, 0);

        if ((DateTime.UtcNow - _lastShiftUtc).TotalSeconds >= ShiftIntervalSeconds)
        {
            _orbitIndex++;
            _lastShiftUtc = DateTime.UtcNow;
        }

        var list = level switch
        {
            PixelShiftLevel.Low => _orbitLow,
            PixelShiftLevel.Medium => _orbitMed,
            PixelShiftLevel.High => _orbitHigh,
            _ => _orbitMed
        };

        return list[_orbitIndex % list.Count];
    }

    private static List<(int X, int Y)> BuildPerimeterOrbit(int maxRadius)
    {
        var pts = new List<(int X, int Y)> { (0, 0) };
        for (int r = 1; r <= maxRadius; r++)
            AppendRing(pts, r);
        for (int r = maxRadius - 1; r >= 1; r--)
            AppendRing(pts, r);
        return pts;
    }

    private static void AppendRing(List<(int X, int Y)> pts, int r)
    {
        for (int x = 0; x <= r; x++) pts.Add((x, -r));
        for (int y = -r + 1; y <= r; y++) pts.Add((r, y));
        for (int x = r - 1; x >= -r; x--) pts.Add((x, r));
        for (int y = r - 1; y >= -r; y--) pts.Add((-r, y));
        for (int x = -r + 1; x < 0; x++) pts.Add((x, -r));
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
