using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NovaOledStudio.Hardware;

public sealed class NovaHidDriver : IDisposable
{
    private const ushort SteelSeriesVid = 0x1038;
    private static readonly Dictionary<ushort, string> SupportedPids = new()
    {
        { 0x12CB, "Arctis Nova Pro Wired" },
        { 0x12CD, "Arctis Nova Pro Wired (GameDAC Gen 2)" },
        { 0x12E0, "Arctis Nova Pro Wireless" },
        { 0x12E5, "Arctis Nova Pro Wireless (Xbox)" },
        { 0x225D, "Arctis Nova Pro Wireless (White)" }
    };

    private readonly object _sync = new();
    private SafeFileHandle? _oledHandle;
    private SafeFileHandle? _infoHandle;
    private HIDP_CAPS _oledCaps;
    private CancellationTokenSource? _listenerCts;
    private OledBitmap? _lastSentFrame;
    private DateTime _lastForcedRefreshUtc = DateTime.MinValue;

    public bool IsConnected { get; private set; }
    public string ConnectedDeviceName { get; private set; } = "Searching...";
    public DateTime LastKnobActivityUtc { get; private set; } = DateTime.MinValue;
    public int? LastHardwareVolume { get; private set; }

    public event Action<int>? HardwareVolumeChanged;

    public bool TryConnect()
    {
        lock (_sync)
        {
            if (IsConnected && _oledHandle is { IsInvalid: false, IsClosed: false })
                return true;

            DisconnectInternal();

            HidD_GetHidGuid(out Guid hidGuid);
            IntPtr hDevInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
                return false;

            SafeFileHandle? foundOled = null;
            SafeFileHandle? foundInfo = null;
            HIDP_CAPS foundOledCaps = default;
            string matchedName = "Arctis Nova Pro";

            try
            {
                uint index = 0;
                var ifData = new SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>()
                };

                while (SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref hidGuid, index++, ref ifData))
                {
                    var detail = new SP_DEVICE_INTERFACE_DETAIL_DATA
                    {
                        cbSize = IntPtr.Size == 8 ? 8 : 6
                    };

                    if (!SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, ref detail, 1024, out _, IntPtr.Zero))
                        continue;

                    string pathLower = detail.DevicePath.ToLowerInvariant();
                    if (!pathLower.Contains("vid_1038"))
                        continue;

                    ushort? matchedPid = null;
                    foreach (var kv in SupportedPids)
                    {
                        if (pathLower.Contains($"pid_{kv.Key:x4}"))
                        {
                            matchedPid = kv.Key;
                            matchedName = kv.Value;
                            break;
                        }
                    }

                    if (matchedPid is null)
                        continue;

                    var handle = CreateFile(
                        detail.DevicePath,
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }

                    if (HidD_GetPreparsedData(handle, out IntPtr preparsed))
                    {
                        try
                        {
                            if (HidP_GetCaps(preparsed, out HIDP_CAPS caps) == HIDP_STATUS_SUCCESS)
                            {
                                if (caps.UsagePage == 0xFFC0 && foundOled is null)
                                {
                                    foundOled = handle;
                                    foundOledCaps = caps;
                                    continue;
                                }
                                if (caps.UsagePage == 0xFF00 && foundInfo is null)
                                {
                                    foundInfo = handle;
                                    continue;
                                }
                            }
                        }
                        finally
                        {
                            HidD_FreePreparsedData(preparsed);
                        }
                    }

                    handle.Dispose();
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(hDevInfo);
            }

            if (foundOled is null)
            {
                foundInfo?.Dispose();
                return false;
            }

            _oledHandle = foundOled;
            _infoHandle = foundInfo;
            _oledCaps = foundOledCaps;
            _lastSentFrame = null;
            ConnectedDeviceName = matchedName;
            IsConnected = true;

            if (_infoHandle is not null)
                StartEventReader(_infoHandle);

            return true;
        }
    }

    private void StartEventReader(SafeFileHandle infoHandle)
    {
        _listenerCts?.Cancel();
        var cts = new CancellationTokenSource();
        _listenerCts = cts;

        Task.Run(() =>
        {
            byte[] buf = new byte[64];
            while (!cts.IsCancellationRequested && !infoHandle.IsClosed && !infoHandle.IsInvalid)
            {
                if (ReadFile(infoHandle, buf, (uint)buf.Length, out uint bytesRead, IntPtr.Zero) && bytesRead > 2)
                {
                    // Report 0x07, cmd 0x25 = physical volume wheel turn on GameDAC
                    if (buf[0] == 0x07 && buf[1] == 0x25)
                    {
                        int rawVol = Math.Max(0, 0x38 - buf[2]);
                        int pct = (int)Math.Round(Math.Clamp(rawVol / 56.0, 0.0, 1.0) * 100);
                        LastHardwareVolume = pct;
                        LastKnobActivityUtc = DateTime.UtcNow;
                        _lastSentFrame = null; // Force full redraw once knob pause finishes
                        HardwareVolumeChanged?.Invoke(pct);
                    }
                }
                else
                {
                    Thread.Sleep(50);
                }
            }
        }, cts.Token);
    }

    public bool DrawFrame(OledBitmap frame, bool force = false)
    {
        lock (_sync)
        {
            if (!IsConnected && !TryConnect())
                return false;

            bool periodicRefreshDue = (DateTime.UtcNow - _lastForcedRefreshUtc).TotalSeconds >= 3.0;
            if (!force && !periodicRefreshDue && frame.ContentEquals(_lastSentFrame))
                return true;

            // Split 128x64 into two 64x64 chunks as required by Nova Pro HID feature report
            if (!SendTile(frame, dstX: 0, dstY: 0, srcX: 0, srcY: 0, w: 64, h: 64) ||
                !SendTile(frame, dstX: 64, dstY: 0, srcX: 64, srcY: 0, w: 64, h: 64))
            {
                DisconnectInternal();
                return false;
            }

            _lastSentFrame = frame.Clone();
            _lastForcedRefreshUtc = DateTime.UtcNow;
            return true;
        }
    }

    private bool SendTile(OledBitmap bitmap, int dstX, int dstY, int srcX, int srcY, int w, int h)
    {
        if (_oledHandle is null || _oledHandle.IsInvalid || _oledHandle.IsClosed)
            return false;

        int reportLen = Math.Max((int)_oledCaps.FeatureReportByteLength, 521);
        byte[] report = new byte[reportLen];
        int paddedH = ((h + 7) / 8) * 8;

        report[0] = 0x06; // HID Report ID
        report[1] = 0x93; // Draw Bitmap Command
        report[2] = (byte)dstX;
        report[3] = (byte)dstY;
        report[4] = (byte)w;
        report[5] = (byte)paddedH;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                if (bitmap.GetPixel(srcX + x, srcY + y))
                {
                    int ri = x * paddedH + y;
                    report[(ri / 8) + 6] |= (byte)(1 << (ri % 8));
                }
            }
        }

        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (HidD_SetFeature(_oledHandle, report, report.Length))
                return true;
            Thread.Sleep((attempt + 1) * 4);
        }
        return false;
    }

    public bool SetBrightness(int level)
    {
        lock (_sync)
        {
            if (!IsConnected && !TryConnect())
                return false;
            if (_oledHandle is null || _oledHandle.IsInvalid)
                return false;

            int outLen = Math.Max((int)_oledCaps.OutputReportByteLength, 64);
            byte[] report = new byte[outLen];
            report[0] = 0x06;
            report[1] = 0x85;
            report[2] = (byte)Math.Clamp(level, 1, 10);

            return WriteFile(_oledHandle, report, (uint)report.Length, out _, IntPtr.Zero);
        }
    }

    public bool ReturnToStockUi()
    {
        lock (_sync)
        {
            if (!IsConnected && !TryConnect())
                return false;
            if (_oledHandle is null || _oledHandle.IsInvalid)
                return false;

            int outLen = Math.Max((int)_oledCaps.OutputReportByteLength, 64);
            byte[] report = new byte[outLen];
            report[0] = 0x06;
            report[1] = 0x95;
            _lastSentFrame = null;

            return WriteFile(_oledHandle, report, (uint)report.Length, out _, IntPtr.Zero);
        }
    }

    public bool BlankScreen()
    {
        var black = new OledBitmap(OledBitmap.ScreenWidth, OledBitmap.ScreenHeight);
        return DrawFrame(black, force: true);
    }

    private void DisconnectInternal()
    {
        IsConnected = false;
        ConnectedDeviceName = "Disconnected";
        _lastSentFrame = null;

        try { _listenerCts?.Cancel(); } catch { }
        _listenerCts = null;

        if (_infoHandle is { IsInvalid: false, IsClosed: false })
        {
            try { CancelIoEx(_infoHandle, IntPtr.Zero); } catch { }
        }
        try { _infoHandle?.Dispose(); } catch { }
        _infoHandle = null;

        try { _oledHandle?.Dispose(); } catch { }
        _oledHandle = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            DisconnectInternal();
        }
    }

    #region Win32 Native Interop

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SP_DEVICE_INTERFACE_DETAIL_DATA
    {
        public int cbSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
        public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll", SetLastError = true)]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] lpReportBuffer, int reportBufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr hDevInfo, IntPtr devInfo, ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr hDevInfo, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, ref SP_DEVICE_INTERFACE_DETAIL_DATA deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr hDevInfo);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToWrite, out uint lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle hFile, IntPtr lpOverlapped);

    #endregion
}
