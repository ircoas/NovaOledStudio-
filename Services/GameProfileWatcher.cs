using System.Diagnostics;
using NovaOledStudio.Models;

namespace NovaOledStudio.Services;

public sealed class GameProfileWatcher
{
    private DateTime _lastScanUtc = DateTime.MinValue;
    private volatile GameAutoProfileRule? _activeMatch;
    private int _isScanning;

    public GameAutoProfileRule? EvaluateActiveRule(AppSettings settings)
    {
        if (!settings.EnableGameAutoProfiles || settings.GameProfiles.Count == 0)
        {
            _activeMatch = null;
            return null;
        }

        var enabledRules = settings.GameProfiles
            .Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.ProcessName))
            .ToList();

        if (enabledRules.Count == 0)
        {
            _activeMatch = null;
            return null;
        }

        if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds >= 2.5 &&
            Interlocked.CompareExchange(ref _isScanning, 1, 0) == 0)
        {
            _lastScanUtc = DateTime.UtcNow;
            Task.Run(() =>
            {
                try
                {
                    var runningNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    Process[] procs = Process.GetProcesses();
                    try
                    {
                        foreach (var p in procs)
                        {
                            try
                            {
                                if (!string.IsNullOrWhiteSpace(p.ProcessName))
                                    runningNames.Add(p.ProcessName.Trim());
                            }
                            catch { }
                        }
                    }
                    finally
                    {
                        foreach (var p in procs)
                        {
                            try { p.Dispose(); } catch { }
                        }
                    }

                    _activeMatch = enabledRules.FirstOrDefault(rule =>
                    {
                        string cleanTarget = rule.ProcessName.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
                        return runningNames.Contains(cleanTarget);
                    });
                }
                catch { }
                finally
                {
                    Interlocked.Exchange(ref _isScanning, 0);
                }
            });
        }

        return _activeMatch;
    }

    public static List<(string ProcessName, string WindowTitle)> GetRunningDesktopApps()
    {
        var list = new List<(string ProcessName, string WindowTitle)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int myPid = Environment.ProcessId;

        Process[] procs = Process.GetProcesses();
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (p.Id == myPid) continue;
                    string title = p.MainWindowTitle ?? string.Empty;
                    string name = p.ProcessName ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(title) && seen.Add(name))
                    {
                        list.Add((name, title));
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        return list.OrderBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
