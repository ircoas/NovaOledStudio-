using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NovaOledStudio;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _activateSignal;
    private CancellationTokenSource? _signalCts;

    private static string GetDesktopScopedKey(string prefix)
    {
        try
        {
            IntPtr hDesk = GetThreadDesktop(GetCurrentThreadId());
            if (hDesk != IntPtr.Zero)
            {
                var sb = new StringBuilder(128);
                if (GetUserObjectInformation(hDesk, 2, sb, sb.Capacity * 2, out _) && sb.Length > 0)
                {
                    string safe = new string(sb.ToString().Where(char.IsLetterOrDigit).ToArray());
                    if (!string.IsNullOrEmpty(safe))
                        return $"{prefix}_{safe}";
                }
            }
        }
        catch { }
        return prefix;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        if (e.Args.Any(a => a.Equals("--test-audio", StringComparison.OrdinalIgnoreCase)))
        {
            using var analyzer = new Services.WasapiAudioAnalyzer();
            Thread.Sleep(1100);
            float[] bands = new float[Services.WasapiAudioAnalyzer.BandCount];
            float[] peaks = new float[Services.WasapiAudioAnalyzer.BandCount];
            float[] wave = new float[Services.WasapiAudioAnalyzer.WaveformPoints];
            analyzer.GetSpectrumSnapshot(bands, peaks, wave);
            string bandStr = string.Join(",", bands.Select(b => b.ToString("0.00")));
            File.WriteAllText(
                Path.Combine(AppContext.BaseDirectory, "audio_test_result.txt"),
                $"Endpoint={analyzer.ActiveEndpointName};MasterPeak={analyzer.MasterPeak:0.0000};Bands=[{bandStr}]");
            Shutdown(0);
            return;
        }

        if (e.Args.Any(a => a.Equals("--test-hid", StringComparison.OrdinalIgnoreCase)))
        {
            using var drv = new Hardware.NovaHidDriver();
            bool conn = drv.TryConnect();
            var bmp = new Hardware.OledBitmap();
            var txt = Hardware.OledBitmap.RenderTextBitmap("NOVA STUDIO v1.0", "Segoe UI", 12f, System.Drawing.FontStyle.Bold);
            bmp.Blit(txt, (128 - txt.Width) / 2, 24);
            bool draw = conn && drv.DrawFrame(bmp, force: true);
            bool brt = conn && drv.SetBrightness(2);
            File.WriteAllText(
                Path.Combine(AppContext.BaseDirectory, "hid_test_result.txt"),
                $"Connected={conn};Device={drv.ConnectedDeviceName};Draw={draw};Brightness={brt}");
            Shutdown(draw ? 0 : 2);
            return;
        }

        string mutexName = GetDesktopScopedKey("NovaOledStudio_v1_Mutex");
        string signalName = GetDesktopScopedKey("NovaOledStudio_v1_Signal");

        _singleInstanceMutex = new Mutex(true, mutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var existingSignal = EventWaitHandle.OpenExisting(signalName);
                existingSignal.Set();
            }
            catch { }

            Shutdown(0);
            return;
        }

        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        _signalCts = new CancellationTokenSource();

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(Models.AppSettings.AppDataDirectory, "last_error.log"),
                    args.Exception.ToString());
            }
            catch { }
        };

        base.OnStartup(e);

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        var win = new MainWindow(startMinimized);
        MainWindow = win;
        if (!startMinimized)
            win.Show();

        StartActivationListener(win, _activateSignal, _signalCts.Token);
    }

    private void StartActivationListener(MainWindow win, EventWaitHandle signal, CancellationToken token)
    {
        var thread = new Thread(() =>
        {
            while (!token.IsCancellationRequested)
            {
                if (signal.WaitOne(500) && !token.IsCancellationRequested)
                {
                    Dispatcher.BeginInvoke(() => win.BringToFrontFromTray());
                }
            }
        })
        {
            IsBackground = true,
            Name = "NovaInstanceActivationListener"
        };
        thread.Start();
    }

    protected override void OnExit(System.Windows.ExitEventArgs e)
    {
        try { _signalCts?.Cancel(); } catch { }
        _signalCts?.Dispose();
        _activateSignal?.Dispose();

        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
