using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace NovaOledStudio.Services;

public sealed class SystemStatsService : IDisposable
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;

    private long _prevRxBytes = -1;
    private long _prevTxBytes = -1;
    private DateTime _prevNetSampleUtc = DateTime.MinValue;

    // NVIDIA NVML user-mode library (official System32 DLL, zero kernel driver needed)
    private bool _nvmlChecked;
    private bool _nvmlAvailable;
    private IntPtr _nvmlDevice;

    // Windows built-in Thermal Zone & GPU Engine counters (fallback for AMD/Intel & CPU temp)
    private bool _countersInitialized;
    private PerformanceCounter? _thermalCounter;
    private List<PerformanceCounter> _gpu3dCounters = new();
    private DateTime _lastGpuCounterRefreshUtc = DateTime.MinValue;

    private DateTime _lastSampleUtc = DateTime.MinValue;
    private readonly object _gate = new();
    private CancellationTokenSource? _bgCts;
    private Thread? _bgThread;
    private int _bgStarted;

    public string CpuName { get; private set; } = "Processor (CPU)";
    public double CpuPercent { get; private set; }
    public double? CpuTempC { get; private set; }
    public double GpuPercent { get; private set; }
    public double? GpuTempC { get; private set; }
    public double GpuVramUsedGb { get; private set; }
    public double GpuVramTotalGb { get; private set; }
    public string GpuName { get; private set; } = "Graphics (GPU)";
    public double RamPercent { get; private set; }
    public double RamUsedGb { get; private set; }
    public double RamTotalGb { get; private set; }
    public double NetDownKbps { get; private set; }
    public double NetUpKbps { get; private set; }

    public string CpuSourceInfo => "Windows Kernel API (kernel32 • GetSystemTimes)";
    public string GpuSourceInfo => _nvmlAvailable
        ? "NVIDIA Official Driver Sensor (System32 • nvml.dll)"
        : "Windows 3D GPU Engine Performance Counter";
    public string RamSourceInfo => "Windows Memory Manager (GlobalMemoryStatusEx)";
    public string NetSourceInfo => "Windows Network Adapter (IPv4InterfaceStatistics)";

    private static string ReadCpuModelName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name
                    .Replace("6-Core Processor", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("8-Core Processor", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("12-Core Processor", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("16-Core Processor", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();
            }
        }
        catch { }
        return "Processor (CPU)";
    }

    public void StartBackgroundSampling(int initialDelayMs = 250)
    {
        if (Interlocked.Exchange(ref _bgStarted, 1) != 0)
            return;

        _bgCts = new CancellationTokenSource();
        var token = _bgCts.Token;

        _bgThread = new Thread(() => BackgroundLoop(initialDelayMs, token))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "NovaSystemStatsWorker"
        };
        _bgThread.Start();
    }

    private void BackgroundLoop(int initialDelayMs, CancellationToken token)
    {
        try
        {
            if (initialDelayMs > 0 && token.WaitHandle.WaitOne(initialDelayMs))
                return;

            CpuName = ReadCpuModelName();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    SampleOnceInternal();
                }
                catch { }

                if (token.WaitHandle.WaitOne(1000))
                    break;
            }
        }
        catch { }
    }

    public void SampleIfDue()
    {
        // Never block the UI thread on NVML/PDH/NIC APIs; ensure background worker is running instead.
        if (Volatile.Read(ref _bgStarted) == 0)
            StartBackgroundSampling(0);
    }

    private void SampleOnceInternal()
    {
        lock (_gate)
        {
            _lastSampleUtc = DateTime.UtcNow;
        }

        SampleCpuAndRam();
        SampleNetwork();
        SampleGpuAndThermals();
    }

    private void SampleCpuAndRam()
    {
        if (GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
        {
            ulong idle = ToUInt64(idleFt);
            ulong kernel = ToUInt64(kernelFt);
            ulong user = ToUInt64(userFt);

            if (_prevKernel != 0)
            {
                ulong idleDiff = idle - _prevIdle;
                ulong totalDiff = (kernel - _prevKernel) + (user - _prevUser);
                if (totalDiff > 0)
                {
                    double busy = 1.0 - ((double)idleDiff / totalDiff);
                    CpuPercent = Math.Clamp(busy * 100.0, 0.0, 100.0);
                }
            }

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
        }

        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
        {
            RamTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            RamUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0);
            RamPercent = Math.Clamp(mem.dwMemoryLoad, 0, 100);
        }
    }

    private void SampleNetwork()
    {
        try
        {
            long rx = 0;
            long tx = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                var stats = nic.GetIPv4Statistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }

            var now = DateTime.UtcNow;
            if (_prevRxBytes >= 0 && _prevNetSampleUtc != DateTime.MinValue)
            {
                double sec = (now - _prevNetSampleUtc).TotalSeconds;
                if (sec > 0.2)
                {
                    NetDownKbps = Math.Max(0, (rx - _prevRxBytes) / 1024.0 / sec);
                    NetUpKbps = Math.Max(0, (tx - _prevTxBytes) / 1024.0 / sec);
                }
            }

            _prevRxBytes = rx;
            _prevTxBytes = tx;
            _prevNetSampleUtc = now;
        }
        catch { }
    }

    private void SampleGpuAndThermals()
    {
        EnsureNvmlInitialized();
        EnsureWindowsCountersInitialized();

        // 1. NVIDIA NVML fast path (utilization + exact die temperature °C)
        if (_nvmlAvailable && _nvmlDevice != IntPtr.Zero)
        {
            try
            {
                if (nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint tempC) == 0 && tempC is > 0 and < 130)
                    GpuTempC = tempC;

                if (nvmlDeviceGetUtilizationRates(_nvmlDevice, out NVML_UTILIZATION util) == 0)
                    GpuPercent = Math.Clamp(util.gpu, 0, 100);

                if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out NVML_MEMORY memInfo) == 0 && memInfo.total > 0)
                {
                    GpuVramTotalGb = memInfo.total / (1024.0 * 1024.0 * 1024.0);
                    GpuVramUsedGb = memInfo.used / (1024.0 * 1024.0 * 1024.0);
                }
            }
            catch { }
        }
        else
        {
            // AMD / Intel fallback via Windows GPU Engine 3D counters
            SampleWindowsGpuCounters();
        }

        // 2. ACPI Thermal Zone counter for CPU / chassis temperature if exposed by motherboard
        if (_thermalCounter is not null)
        {
            try
            {
                float rawTenthsKelvin = _thermalCounter.NextValue();
                if (rawTenthsKelvin > 2732f && rawTenthsKelvin < 4000f)
                {
                    double c = (rawTenthsKelvin / 10.0) - 273.15;
                    if (c is > 5 and < 120)
                        CpuTempC = Math.Round(c, 0);
                }
            }
            catch { }
        }
    }

    private void EnsureNvmlInitialized()
    {
        if (_nvmlChecked) return;
        _nvmlChecked = true;

        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) == 0 && _nvmlDevice != IntPtr.Zero)
            {
                _nvmlAvailable = true;
                var sb = new StringBuilder(96);
                if (nvmlDeviceGetName(_nvmlDevice, sb, (uint)sb.Capacity) == 0)
                {
                    string rawName = sb.ToString().Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase).Trim();
                    if (!string.IsNullOrWhiteSpace(rawName))
                        GpuName = rawName;
                }
            }
        }
        catch
        {
            _nvmlAvailable = false;
        }
    }

    private void EnsureWindowsCountersInitialized()
    {
        if (_countersInitialized) return;
        _countersInitialized = true;

        try
        {
            var cat = new PerformanceCounterCategory("Thermal Zone Information");
            string[] instances = cat.GetInstanceNames();
            if (instances.Length > 0)
            {
                _thermalCounter = new PerformanceCounter("Thermal Zone Information", "High Precision Temperature", instances[0], readOnly: true);
                _ = _thermalCounter.NextValue();
            }
        }
        catch { }
    }

    private void SampleWindowsGpuCounters()
    {
        try
        {
            if ((DateTime.UtcNow - _lastGpuCounterRefreshUtc).TotalSeconds > 20 || _gpu3dCounters.Count == 0)
            {
                foreach (var c in _gpu3dCounters) c.Dispose();
                _gpu3dCounters.Clear();

                var cat = new PerformanceCounterCategory("GPU Engine");
                foreach (string inst in cat.GetInstanceNames())
                {
                    if (inst.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                    {
                        var pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", inst, readOnly: true);
                        _ = pc.NextValue();
                        _gpu3dCounters.Add(pc);
                    }
                }
                _lastGpuCounterRefreshUtc = DateTime.UtcNow;
                return;
            }

            double sum = 0;
            foreach (var pc in _gpu3dCounters)
            {
                try { sum += pc.NextValue(); } catch { }
            }
            GpuPercent = Math.Clamp(sum, 0.0, 100.0);
        }
        catch { }
    }

    public static string FormatSpeedShort(double kbps)
    {
        if (kbps >= 1024.0)
            return $"{kbps / 1024.0:0.0}MB/s";
        return $"{kbps:0}KB/s";
    }

    public void Dispose()
    {
        try { _bgCts?.Cancel(); } catch { }
        try { _bgThread?.Join(300); } catch { }
        try { _bgCts?.Dispose(); } catch { }

        try { _thermalCounter?.Dispose(); } catch { }
        foreach (var c in _gpu3dCounters)
        {
            try { c.Dispose(); } catch { }
        }
        _gpu3dCounters.Clear();

        if (_nvmlAvailable)
        {
            try { nvmlShutdown(); } catch { }
        }
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NVML_UTILIZATION
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NVML_MEMORY
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);

    [DllImport("nvml.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint temp);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NVML_UTILIZATION utilization);

    [DllImport("nvml.dll", ExactSpelling = true)]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NVML_MEMORY memory);
}
