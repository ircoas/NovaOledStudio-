using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NovaOledStudio.Services;

public sealed record ActiveAudioProcessInfo(uint ProcessId, string ProcessName, string WindowTitle, float PeakLevel);
public sealed record AudioEndpointChoice(string Id, string FriendlyName, float CurrentPeak);

public sealed class WasapiAudioAnalyzer : IDisposable
{
    public const int BandCount = 16;
    public const int WaveformPoints = 64;
    private const int FftSize = 512;

    private readonly object _dataLock = new();
    private readonly float[] _smoothedBands = new float[BandCount];
    private readonly float[] _peakBands = new float[BandCount];
    private readonly float[] _waveform = new float[WaveformPoints];
    private readonly float[] _ringBuffer = new float[FftSize];
    private int _ringWritePos;

    private CancellationTokenSource? _cts;
    private int _started;
    private List<ActiveAudioProcessInfo> _activeAudioProcesses = new();
    private List<AudioEndpointChoice> _availableEndpoints = new();
    private DateTime _lastSessionScanUtc = DateTime.MinValue;
    private DateTime _lastSwitchCheckUtc = DateTime.MinValue;
    private float _masterPeak;

    public double Gain { get; set; } = 1.6;
    /// <summary>
    /// "Auto" (default) automatically locks onto active Sonar / Arctis Nova Pro endpoint with audio, or specific endpoint ID.
    /// </summary>
    public string PreferredEndpointId { get; set; } = "Auto";
    public string ActiveEndpointName { get; private set; } = "Searching for Audio Output...";
    public float MasterPeak => _masterPeak;
    public bool IsAudioPlaying => _masterPeak > 0.005f;

    public WasapiAudioAnalyzer(bool autoStart = true)
    {
        if (autoStart)
            Start();
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            StartLoopbackCapture();
    }

    public void GetSpectrumSnapshot(float[] bandsOut, float[] peaksOut, float[] waveOut)
    {
        lock (_dataLock)
        {
            Array.Copy(_smoothedBands, bandsOut, Math.Min(BandCount, bandsOut.Length));
            Array.Copy(_peakBands, peaksOut, Math.Min(BandCount, peaksOut.Length));
            Array.Copy(_waveform, waveOut, Math.Min(WaveformPoints, waveOut.Length));
        }
    }

    public IReadOnlyList<ActiveAudioProcessInfo> GetActiveAudioProcesses()
    {
        lock (_dataLock)
        {
            return _activeAudioProcesses.ToList();
        }
    }

    public IReadOnlyList<AudioEndpointChoice> GetAvailableEndpoints()
    {
        lock (_dataLock)
        {
            return _availableEndpoints.ToList();
        }
    }

    private void StartLoopbackCapture()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        var thread = new Thread(() => CaptureLoop(token))
        {
            IsBackground = true,
            Name = "NovaWasapiSonarLoopback"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    private void CaptureLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            IntPtr mixFormatPtr = IntPtr.Zero;

            try
            {
                Type? enumType = Type.GetTypeFromCLSID(ClsidMMDeviceEnumerator);
                if (enumType is null)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumType);
                if (enumerator is null)
                {
                    Thread.Sleep(1500);
                    continue;
                }

                var selected = SelectBestEndpoint(enumerator, PreferredEndpointId);
                if (selected.Device is null)
                {
                    ActiveEndpointName = "No Audio Output Found";
                    Thread.Sleep(1500);
                    continue;
                }

                device = selected.Device;
                string openedId = selected.Id;
                ActiveEndpointName = selected.Name;

                Guid iidAudioClient = IidIAudioClient;
                if (device.Activate(ref iidAudioClient, CLSCTX_ALL, IntPtr.Zero, out object clientObj) != 0)
                {
                    Thread.Sleep(1200);
                    continue;
                }

                audioClient = (IAudioClient)clientObj;
                if (audioClient.GetMixFormat(out mixFormatPtr) != 0 || mixFormatPtr == IntPtr.Zero)
                {
                    Thread.Sleep(1200);
                    continue;
                }

                ushort formatTag = (ushort)Marshal.ReadInt16(mixFormatPtr, 0);
                int channels = Math.Max(1, (int)(ushort)Marshal.ReadInt16(mixFormatPtr, 2));
                int bitsPerSample = (ushort)Marshal.ReadInt16(mixFormatPtr, 14);
                int cbSize = (ushort)Marshal.ReadInt16(mixFormatPtr, 16);
                int bytesPerSample = Math.Max(2, bitsPerSample / 8);
                int frameBytes = channels * bytesPerSample;

                bool isFloat = formatTag == 3; // WAVE_FORMAT_IEEE_FLOAT
                if (formatTag == 0xFFFE && cbSize >= 22) // WAVE_FORMAT_EXTENSIBLE (SubFormat at byte offset 24)
                {
                    Guid subFormat = Marshal.PtrToStructure<Guid>(mixFormatPtr + 24);
                    isFloat = subFormat == SubtypeIeeeFloat;
                }

                // 35ms loopback buffer
                if (audioClient.Initialize(0, 0x00020000, 350_000, 0, mixFormatPtr, IntPtr.Zero) != 0)
                {
                    Thread.Sleep(1200);
                    continue;
                }

                Guid iidCapture = IidIAudioCaptureClient;
                if (audioClient.GetService(ref iidCapture, out object capObj) != 0)
                {
                    Thread.Sleep(1200);
                    continue;
                }

                captureClient = (IAudioCaptureClient)capObj;
                audioClient.Start();

                DateTime lastPacketTime = DateTime.UtcNow;

                while (!token.IsCancellationRequested)
                {
                    bool gotNonSilent = false;
                    while (captureClient.GetNextPacketSize(out uint packetFrames) == 0 && packetFrames > 0)
                    {
                        if (captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _) != 0)
                            break;

                        try
                        {
                            bool isSilent = (flags & 0x2) != 0;
                            if (!isSilent && numFrames > 0 && dataPtr != IntPtr.Zero)
                            {
                                FeedPcmFrames(dataPtr, (int)numFrames, channels, bytesPerSample, frameBytes, isFloat);
                                gotNonSilent = true;
                                lastPacketTime = DateTime.UtcNow;
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }
                    }

                    if (gotNonSilent)
                    {
                        ComputeFftBands();
                    }
                    else if ((DateTime.UtcNow - lastPacketTime).TotalMilliseconds > 70)
                    {
                        DecayBandsOnSilence();
                    }

                    // Scan all active endpoints for per-app audio (Soundpad, Spotify, YT Music) & dynamic Sonar channel switch
                    if ((DateTime.UtcNow - _lastSessionScanUtc).TotalMilliseconds >= 750)
                    {
                        _lastSessionScanUtc = DateTime.UtcNow;
                        ScanAllEndpointsAndSessions(enumerator);
                    }

                    // Check if user changed endpoint preference OR if Auto mode detects audio on another Sonar/Nova channel
                    if ((DateTime.UtcNow - _lastSwitchCheckUtc).TotalMilliseconds >= 900)
                    {
                        _lastSwitchCheckUtc = DateTime.UtcNow;
                        if (ShouldSwitchEndpoint(openedId))
                            break; // Re-enter outer loop to bind immediately to active endpoint
                    }

                    Thread.Sleep(16);
                }

                audioClient.Stop();
            }
            catch
            {
                Thread.Sleep(1000);
            }
            finally
            {
                if (mixFormatPtr != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(mixFormatPtr);
                ReleaseCom(captureClient);
                ReleaseCom(audioClient);
                ReleaseCom(device);
                ReleaseCom(enumerator);
            }
        }
    }

    private bool ShouldSwitchEndpoint(string currentOpenedId)
    {
        if (!string.Equals(PreferredEndpointId, "Auto", StringComparison.OrdinalIgnoreCase))
            return !string.Equals(PreferredEndpointId, currentOpenedId, StringComparison.OrdinalIgnoreCase);

        // In Auto mode: if current endpoint is playing audio, stay locked onto it smoothly!
        if (_masterPeak > 0.006f)
            return false;

        List<AudioEndpointChoice> snapshot;
        lock (_dataLock)
        {
            snapshot = _availableEndpoints.ToList();
        }

        // Look for another endpoint that currently HAS active audio (> 0.012 peak)
        var activeCandidate = ChooseBestFromList(snapshot, defaultId: null);
        if (activeCandidate is not null &&
            activeCandidate.CurrentPeak > 0.012f &&
            !string.Equals(activeCandidate.Id, currentOpenedId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private (IMMDevice? Device, string Id, string Name) SelectBestEndpoint(IMMDeviceEnumerator enumerator, string preferredId)
    {
        string defaultId = string.Empty;
        if (enumerator.GetDefaultAudioEndpoint(0, 0, out IMMDevice? defDev) == 0 && defDev is not null)
        {
            defDev.GetId(out defaultId);
            ReleaseCom(defDev);
        }

        if (enumerator.EnumAudioEndpoints(0, 1, out IMMDeviceCollection? col) != 0 || col is null)
            return (null, string.Empty, string.Empty);

        var items = new List<(IMMDevice Dev, AudioEndpointChoice Info)>();
        try
        {
            col.GetCount(out uint count);
            for (uint i = 0; i < count; i++)
            {
                if (col.Item(i, out IMMDevice d) != 0 || d is null) continue;
                d.GetId(out string id);
                string name = ReadDeviceFriendlyName(d);
                float peak = ReadDevicePeak(d);
                items.Add((d, new AudioEndpointChoice(id, name, peak)));
            }

            lock (_dataLock)
            {
                _availableEndpoints = items.Select(x => x.Info).ToList();
            }

            if (items.Count == 0)
                return (null, string.Empty, string.Empty);

            // Specific user choice?
            if (!string.Equals(preferredId, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                var exact = items.FirstOrDefault(x => string.Equals(x.Info.Id, preferredId, StringComparison.OrdinalIgnoreCase));
                if (exact.Dev is not null)
                {
                    foreach (var other in items.Where(x => !ReferenceEquals(x.Dev, exact.Dev)))
                        ReleaseCom(other.Dev);
                    return (exact.Dev, exact.Info.Id, exact.Info.FriendlyName);
                }
            }

            var bestChoice = ChooseBestFromList(items.Select(x => x.Info).ToList(), defaultId) ?? items[0].Info;
            var chosen = items.First(x => x.Info.Id == bestChoice.Id);

            foreach (var other in items.Where(x => !ReferenceEquals(x.Dev, chosen.Dev)))
                ReleaseCom(other.Dev);

            return (chosen.Dev, chosen.Info.Id, chosen.Info.FriendlyName);
        }
        finally
        {
            ReleaseCom(col);
        }
    }

    private static AudioEndpointChoice? ChooseBestFromList(List<AudioEndpointChoice> endpoints, string? defaultId)
    {
        if (endpoints.Count == 0) return null;

        // 1. Any endpoint actively playing audio right now:
        //    Strongly prefer physical "Arctis Nova Pro" master mix if it has audio (it carries Sonar Gaming + Media + Chat combined!)
        var novaHardwareActive = endpoints.FirstOrDefault(e =>
            e.CurrentPeak > 0.008f &&
            e.FriendlyName.Contains("Arctis Nova Pro", StringComparison.OrdinalIgnoreCase) &&
            !e.FriendlyName.Contains("Microphone", StringComparison.OrdinalIgnoreCase));
        if (novaHardwareActive is not null)
            return novaHardwareActive;

        var loudestActive = endpoints
            .Where(e => e.CurrentPeak > 0.008f && !e.FriendlyName.Contains("Microphone", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.CurrentPeak)
            .FirstOrDefault();
        if (loudestActive is not null)
            return loudestActive;

        // 2. When silent, prefer physical "Arctis Nova Pro" headset output (Sonar Master Mix target!)
        var novaHardware = endpoints.FirstOrDefault(e =>
            e.FriendlyName.Contains("Arctis Nova Pro", StringComparison.OrdinalIgnoreCase) &&
            !e.FriendlyName.Contains("Microphone", StringComparison.OrdinalIgnoreCase));
        if (novaHardware is not null)
            return novaHardware;

        // 3. Fallback to Windows default render endpoint
        if (!string.IsNullOrEmpty(defaultId))
        {
            var def = endpoints.FirstOrDefault(e => e.Id == defaultId);
            if (def is not null) return def;
        }

        return endpoints[0];
    }

    private void ScanAllEndpointsAndSessions(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.EnumAudioEndpoints(0, 1, out IMMDeviceCollection? col) != 0 || col is null)
            return;

        var detectedProcs = new List<ActiveAudioProcessInfo>();
        var endpointList = new List<AudioEndpointChoice>();

        try
        {
            col.GetCount(out uint epCount);
            for (uint e = 0; e < epCount; e++)
            {
                if (col.Item(e, out IMMDevice dev) != 0 || dev is null) continue;
                try
                {
                    dev.GetId(out string id);
                    string name = ReadDeviceFriendlyName(dev);
                    float epPeak = ReadDevicePeak(dev);
                    endpointList.Add(new AudioEndpointChoice(id, name, epPeak));

                    if (epPeak <= 0.002f) continue;

                    ScanDeviceSessions(dev, detectedProcs);
                }
                finally
                {
                    ReleaseCom(dev);
                }
            }

            lock (_dataLock)
            {
                _availableEndpoints = endpointList;
                _activeAudioProcesses = detectedProcs;
            }
        }
        catch { }
        finally
        {
            ReleaseCom(col);
        }
    }

    private static void ScanDeviceSessions(IMMDevice device, List<ActiveAudioProcessInfo> detected)
    {
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            Guid iidMgr = IidIAudioSessionManager2;
            if (device.Activate(ref iidMgr, CLSCTX_ALL, IntPtr.Zero, out object mgrObj) != 0)
                return;

            mgr = (IAudioSessionManager2)mgrObj;
            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum is null)
                return;

            if (sessionEnum.GetCount(out int count) != 0)
                return;

            for (int i = 0; i < count; i++)
            {
                if (sessionEnum.GetSession(i, out IAudioSessionControl ctrl) != 0 || ctrl is null)
                    continue;

                try
                {
                    // ReSharper disable once SuspiciousTypeConversion.Global
                    if (ctrl is IAudioSessionControl2 ctrl2 && ctrl is IAudioMeterInformation meter)
                    {
                        if (meter.GetPeakValue(out float peak) == 0 && peak > 0.004f &&
                            ctrl2.GetProcessId(out uint pid) == 0 && pid > 0)
                        {
                            if (detected.Any(d => d.ProcessId == pid && d.PeakLevel >= peak))
                                continue;

                            try
                            {
                                using var proc = Process.GetProcessById((int)pid);
                                detected.RemoveAll(d => d.ProcessId == pid);
                                detected.Add(new ActiveAudioProcessInfo(
                                    pid,
                                    proc.ProcessName ?? string.Empty,
                                    proc.MainWindowTitle ?? string.Empty,
                                    peak));
                            }
                            catch { }
                        }
                    }
                }
                finally
                {
                    ReleaseCom(ctrl);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(mgr);
        }
    }

    private static string ReadDeviceFriendlyName(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0, out store) == 0 && store is not null)
            {
                var pkey = new PROPERTYKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 };
                if (store.GetValue(ref pkey, out PROPVARIANT pv) == 0 && pv.vt == 31 && pv.val != IntPtr.Zero)
                {
                    string? s = Marshal.PtrToStringUni(pv.val);
                    if (!string.IsNullOrWhiteSpace(s))
                        return s.Replace("(SteelSeries Sonar Virtual Audio Device)", "").Trim();
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(store);
        }
        return "Audio Output";
    }

    private static float ReadDevicePeak(IMMDevice dev)
    {
        object? meterObj = null;
        try
        {
            Guid iidMeter = IidIAudioMeterInformation;
            if (dev.Activate(ref iidMeter, CLSCTX_ALL, IntPtr.Zero, out meterObj) == 0 &&
                meterObj is IAudioMeterInformation meter &&
                meter.GetPeakValue(out float pk) == 0)
            {
                return pk;
            }
        }
        catch { }
        finally
        {
            ReleaseCom(meterObj);
        }
        return 0f;
    }

    private void FeedPcmFrames(IntPtr dataPtr, int numFrames, int channels, int bytesPerSample, int frameBytes, bool isFloat)
    {
        int totalBytes = numFrames * frameBytes;
        byte[] raw = new byte[totalBytes];
        Marshal.Copy(dataPtr, raw, 0, totalBytes);

        float localPeak = 0f;
        for (int f = 0; f < numFrames; f++)
        {
            int baseIdx = f * frameBytes;
            float mono = 0f;

            if (isFloat && bytesPerSample == 4)
            {
                // Average active channels (handles both 2ch stereo and 8ch Sonar 7.1)
                int activeCh = Math.Min(channels, 2);
                for (int c = 0; c < activeCh; c++)
                    mono += BitConverter.ToSingle(raw, baseIdx + c * 4);
                mono /= activeCh;
            }
            else if (bytesPerSample == 2)
            {
                int activeCh = Math.Min(channels, 2);
                for (int c = 0; c < activeCh; c++)
                    mono += BitConverter.ToInt16(raw, baseIdx + c * 2) / 32768f;
                mono /= activeCh;
            }

            if (float.IsNaN(mono) || float.IsInfinity(mono))
                mono = 0f;

            float abs = Math.Abs(mono);
            if (abs > localPeak) localPeak = abs;

            _ringBuffer[_ringWritePos] = mono;
            _ringWritePos = (_ringWritePos + 1) & (FftSize - 1);
        }

        _masterPeak = Math.Max(localPeak, _masterPeak * 0.85f);
    }

    private void ComputeFftBands()
    {
        double[] re = new double[FftSize];
        double[] im = new double[FftSize];
        float[] waveLocal = new float[WaveformPoints];

        int readStart = _ringWritePos;
        for (int i = 0; i < FftSize; i++)
        {
            float sample = _ringBuffer[(readStart + i) & (FftSize - 1)];
            double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (FftSize - 1)));
            re[i] = sample * w;
        }

        int waveStep = FftSize / WaveformPoints;
        double gain = Gain;
        for (int i = 0; i < WaveformPoints; i++)
        {
            float s = _ringBuffer[(readStart + i * waveStep) & (FftSize - 1)];
            waveLocal[i] = (float)Math.Clamp(s * gain * 1.6, -1.0, 1.0);
        }

        FftInPlace(re, im);

        float[] targetBands = new float[BandCount];
        const double minBin = 1.0;
        const double maxBin = 210.0;

        for (int b = 0; b < BandCount; b++)
        {
            double t0 = (double)b / BandCount;
            double t1 = (double)(b + 1) / BandCount;
            int binStart = Math.Max(1, (int)Math.Floor(minBin * Math.Pow(maxBin / minBin, t0)));
            int binEnd = Math.Max(binStart + 1, (int)Math.Ceiling(minBin * Math.Pow(maxBin / minBin, t1)));
            binEnd = Math.Min(FftSize / 2 - 1, binEnd);

            double sum = 0;
            int count = 0;
            for (int k = binStart; k <= binEnd; k++)
            {
                double mag = Math.Sqrt(re[k] * re[k] + im[k] * im[k]) / (FftSize * 0.22);
                sum += mag;
                count++;
            }

            double avg = count > 0 ? sum / count : 0;
            double tilt = 1.0 + b * 0.25;
            double scaled = Math.Sqrt(avg * tilt * 16.0) * gain * 0.72;
            targetBands[b] = (float)Math.Clamp(scaled, 0.0, 1.0);
        }

        lock (_dataLock)
        {
            for (int b = 0; b < BandCount; b++)
            {
                float cur = _smoothedBands[b];
                float nxt = targetBands[b];
                _smoothedBands[b] = nxt > cur ? (cur * 0.30f + nxt * 0.70f) : (cur * 0.76f + nxt * 0.24f);

                if (_smoothedBands[b] >= _peakBands[b])
                    _peakBands[b] = _smoothedBands[b];
                else
                    _peakBands[b] = Math.Max(0f, _peakBands[b] - 0.030f);
            }

            Array.Copy(waveLocal, _waveform, WaveformPoints);
        }
    }

    private void DecayBandsOnSilence()
    {
        _masterPeak *= 0.75f;
        if (_masterPeak < 0.001f) _masterPeak = 0f;

        lock (_dataLock)
        {
            for (int b = 0; b < BandCount; b++)
            {
                _smoothedBands[b] *= 0.75f;
                if (_smoothedBands[b] < 0.01f) _smoothedBands[b] = 0f;
                _peakBands[b] = Math.Max(_smoothedBands[b], _peakBands[b] - 0.032f);
            }
            for (int i = 0; i < WaveformPoints; i++)
                _waveform[i] *= 0.75f;
        }
    }

    private static void FftInPlace(double[] re, double[] im)
    {
        int n = re.Length;
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
            int m = n >> 1;
            while (m >= 1 && j >= m)
            {
                j -= m;
                m >>= 1;
            }
            j += m;
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wlenRe = Math.Cos(ang);
            double wlenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0, wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int uIdx = i + k;
                    int vIdx = uIdx + half;
                    double vRe = re[vIdx] * wRe - im[vIdx] * wIm;
                    double vIm = re[vIdx] * wIm + im[vIdx] * wRe;

                    re[vIdx] = re[uIdx] - vRe;
                    im[vIdx] = im[uIdx] - vIm;
                    re[uIdx] += vRe;
                    im[uIdx] += vIm;

                    double nextWRe = wRe * wlenRe - wIm * wlenIm;
                    wIm = wRe * wlenIm + wIm * wlenRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try { Marshal.ReleaseComObject(obj); } catch { }
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
    }

    #region CoreAudio COM Interfaces

    private const int CLSCTX_ALL = 23;
    private static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr val; public IntPtr val2; }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr SessionControl);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr AudioSessionGuid, uint StreamFlags, out IntPtr AudioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int SessionCount);
        [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl Session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl { }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName(out IntPtr pRetVal);
        [PreserveSig] int SetDisplayName(IntPtr Value, IntPtr EventContext);
        [PreserveSig] int GetIconPath(out IntPtr pRetVal);
        [PreserveSig] int SetIconPath(IntPtr Value, IntPtr EventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(IntPtr Override, IntPtr EventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        [PreserveSig] int GetSessionIdentifier(out IntPtr pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
    }

    #endregion
}
