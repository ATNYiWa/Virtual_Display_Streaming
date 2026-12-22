using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace VDStream.VirtualDisplay;

public sealed class RawDisplayInfo
{
    public string DeviceName { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public string MonitorName { get; set; } = "";
    public string MonitorId { get; set; } = "";
    public bool Active { get; set; }
    public bool Primary { get; set; }
    public int? VirtualIndex { get; set; }
}

/// <summary>Win32 display enumeration and mode switching (user32.dll).</summary>
public static class DisplayNative
{
    private const uint DISPLAY_DEVICE_ACTIVE = 0x1;
    private const uint DISPLAY_DEVICE_ATTACHED = 0x2;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;
    private const uint DISPLAY_DEVICE_MIRRORING_DRIVER = 0x8;
    private const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;

    private const uint DM_POSITION = 0x20;
    private const uint DM_PELSWIDTH = 0x80000;
    private const uint DM_PELSHEIGHT = 0x100000;
    private const uint DM_DISPLAYFREQUENCY = 0x400000;
    private const uint CDS_UPDATEREGISTRY = 0x1;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const int DISP_CHANGE_RESTART = 1;

    private static readonly Regex UidRegex = new(@"UID(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static void EnsureDpiAwareness()
    {
        try
        {
            // PROCESS_PER_MONITOR_DPI_AWARE = -3, DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4.
            // The app manifest already requests PerMonitorV2; this call is a fallback for
            // unusual hosting scenarios where the manifest is ignored.
            if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                SetProcessDPIAware();
        }
        catch
        {
            // Older Windows builds: manifest handles it.
        }
    }

    /// <summary>
    /// Asks Windows to extend the desktop across every connected display. A newly attached
    /// IDD monitor can otherwise replace the existing display as the sole primary screen.
    /// </summary>
    public static bool TryExtendTopology(out int errorCode)
    {
        const uint SDC_TOPOLOGY_EXTEND = 0x4;
        const uint SDC_APPLY = 0x80;
        errorCode = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_TOPOLOGY_EXTEND | SDC_APPLY);
        return errorCode == 0;
    }

    public static List<RawDisplayInfo> EnumerateRaw()
    {
        var result = new List<RawDisplayInfo>();
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };

        for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_MIRRORING_DRIVER) != 0)
            {
                dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                continue;
            }

            var adapterName = dd.DeviceName ?? "";
            var adapterString = dd.DeviceString ?? "";
            var active = (dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0;
            var primary = (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;
            var foundMonitor = false;

            var mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint j = 0; EnumDisplayDevicesW(adapterName, j, ref mon, EDD_GET_DEVICE_INTERFACE_NAME); j++)
            {
                var attached = (mon.StateFlags & DISPLAY_DEVICE_ATTACHED) != 0;
                if (attached)
                {
                    foundMonitor = true;
                    var monitorId = mon.DeviceID ?? "";
                    var monitorName = mon.DeviceString ?? "";
                    result.Add(new RawDisplayInfo
                    {
                        DeviceName = adapterName,
                        AdapterName = adapterString,
                        MonitorName = monitorName,
                        MonitorId = monitorId,
                        Active = active,
                        Primary = primary,
                        VirtualIndex = ParseVirtualIndex(monitorId, adapterString, monitorName),
                    });
                }
                mon = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            }

            if (!foundMonitor)
            {
                result.Add(new RawDisplayInfo
                {
                    DeviceName = adapterName,
                    AdapterName = adapterString,
                    MonitorName = "",
                    MonitorId = "",
                    Active = active,
                    Primary = primary,
                    VirtualIndex = IsParsecAdapter(adapterString) ? 0 : null,
                });
            }

            dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        }

        return result;
    }

    private static bool IsParsecAdapter(string adapter)
        => adapter.Contains("Parsec", StringComparison.OrdinalIgnoreCase) &&
           adapter.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase);

    private static bool IsParsecMonitor(string monitorId, string monitorName)
        => monitorId.Contains(ParsecVdd.MonitorId, StringComparison.OrdinalIgnoreCase) ||
           monitorName.Contains(ParsecVdd.MonitorName, StringComparison.OrdinalIgnoreCase);

    private static int? ParseVirtualIndex(string monitorId, string adapterName, string monitorName)
    {
        if (!IsParsecMonitor(monitorId, monitorName) && !IsParsecAdapter(adapterName))
            return null;

        var match = UidRegex.Match(monitorId);
        if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uid))
        {
            // VDD monitor target ids start at 0x100 (UID256) for driver index 0.
            if (uid >= 0x100 && uid < 0x100 + 16)
                return uid - 0x100;
        }

        return null;
    }

    public static bool TryGetCurrentMode(string deviceName, out DEVMODE mode)
    {
        mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettingsW(deviceName, unchecked((uint)-1), ref mode))
            return false;
        return mode.dmPelsWidth > 0 && mode.dmPelsHeight > 0;
    }

    public static List<DisplayModeDto> EnumerateModes(string deviceName)
    {
        var seen = new HashSet<(int, int, int)>();
        var list = new List<DisplayModeDto>();
        var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        for (uint i = 0; EnumDisplaySettingsW(deviceName, i, ref dm); i++)
        {
            var w = (int)dm.dmPelsWidth;
            var h = (int)dm.dmPelsHeight;
            var hz = (int)dm.dmDisplayFrequency;
            if (w < 320 || h < 240 || hz <= 0) continue;
            if (seen.Add((w, h, hz)))
                list.Add(new DisplayModeDto { Width = w, Height = h, Hz = hz });
            dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        }

        list.Sort((a, b) =>
        {
            var c = b.Width.CompareTo(a.Width);
            if (c != 0) return c;
            c = b.Height.CompareTo(a.Height);
            return c != 0 ? c : b.Hz.CompareTo(a.Hz);
        });
        return list;
    }

    public static bool TrySetMode(string deviceName, int width, int height, int hz, List<DisplayModeDto>? knownModes, out string detail)
    {
        detail = "";
        var modes = knownModes is { Count: > 0 } ? knownModes : EnumerateModes(deviceName);
        var candidates = modes.Where(m => m.Width == width && m.Height == height).ToList();
        if (candidates.Count == 0)
        {
            detail = $"该显示器不支持 {width}×{height}";
            return false;
        }

        int chosenHz;
        if (hz > 0 && candidates.Any(m => m.Hz == hz))
        {
            chosenHz = hz;
        }
        else if (candidates.Any(m => m.Hz == 60))
        {
            chosenHz = 60;
        }
        else
        {
            chosenHz = candidates.OrderBy(m => Math.Abs(m.Hz - (hz > 0 ? hz : 60))).First().Hz;
        }

        if (!TryGetCurrentMode(deviceName, out var dm))
        {
            detail = "无法读取当前显示模式";
            return false;
        }

        dm.dmPelsWidth = (uint)width;
        dm.dmPelsHeight = (uint)height;
        dm.dmDisplayFrequency = (uint)chosenHz;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;

        var rc = ChangeDisplaySettingsExW(deviceName, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        if (rc == DISP_CHANGE_SUCCESSFUL)
        {
            detail = $"{width}×{height} @ {chosenHz}Hz";
            return true;
        }

        if (rc == DISP_CHANGE_RESTART)
        {
            detail = "需要重启才能应用该显示模式";
            return false;
        }

        detail = $"ChangeDisplaySettingsEx 失败 (code {rc})";
        return false;
    }

    // ---------------------------------------------------------------------
    // Interop
    // ---------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplayDevicesW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDisplaySettingsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, uint iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW", SetLastError = true)]
    private static extern int ChangeDisplaySettingsExW(string? lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd,
        uint dwflags, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint numPathArrayElements, IntPtr pathArray, uint numModeInfoArrayElements,
        IntPtr modeInfoArray, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDPIAware();
}
