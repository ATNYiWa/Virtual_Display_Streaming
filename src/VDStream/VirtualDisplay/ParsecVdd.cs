using System.Runtime.InteropServices;
using System.Text;

namespace VDStream.VirtualDisplay;

public enum VddDriverStatus
{
    Ok = 0,
    Inaccessible = 1,
    Unknown = 2,
    UnknownProblem = 3,
    Disabled = 4,
    DriverError = 5,
    RestartRequired = 6,
    DisabledService = 7,
    NotInstalled = 8,
}

/// <summary>
/// Native access to the signed Parsec Virtual Display Driver (VDD).
/// Protocol reference: https://github.com/nomi-san/parsec-vdd (MIT).
/// </summary>
public static class ParsecVdd
{
    public const string HardwareId = @"Root\Parsec\VDA";
    public const string AdapterName = "Parsec Virtual Display Adapter";
    public const string MonitorName = "ParsecVDA";
    public const string MonitorId = "PSCCDD0";
    public const int MaxDisplays = 8;

    public static readonly Guid AdapterInterfaceGuid = new("00b41627-04c4-429e-a26e-0265cf50c8fa");
    public static readonly Guid DisplayClassGuid = new("4d36e968-e325-11ce-bfc1-08002be10318");

    private const uint IoctlAdd = 0x0022e004;
    private const uint IoctlRemove = 0x0022a008;
    private const uint IoctlUpdate = 0x0022a00c;
    private const uint IoctlVersion = 0x0022e010;

    public const int AddRemoveTimeoutMs = 5000;

    // ---------------------------------------------------------------------
    // Driver status (SetupDi + Configuration Manager)
    // ---------------------------------------------------------------------

    public static VddDriverStatus QueryDriverStatus(out uint problemCode)
    {
        problemCode = 0;
        var classGuid = DisplayClassGuid;
        var devInfo = SetupDiGetClassDevsW(ref classGuid, null, IntPtr.Zero, DIGCF_PRESENT);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return VddDriverStatus.Inaccessible;

        var status = VddDriverStatus.NotInstalled;
        try
        {
            var buffer = new byte[1024];
            for (uint index = 0; ; index++)
            {
                var info = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                if (!SetupDiEnumDeviceInfo(devInfo, index, ref info))
                    break;

                if (!SetupDiGetDeviceRegistryPropertyW(devInfo, ref info, SPDRP_HARDWAREID, out var regType,
                        buffer, (uint)buffer.Length, out var required))
                    continue;

                if (regType != REG_MULTI_SZ && regType != REG_SZ)
                    continue;

                var text = Encoding.Unicode.GetString(buffer, 0, (int)Math.Min(required, (uint)buffer.Length));
                foreach (var id in text.Split('\0'))
                {
                    if (!string.Equals(id, HardwareId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (CM_Get_DevNode_Status(out var devStatus, out var problem, info.DevInst, 0) != CR_SUCCESS)
                        return VddDriverStatus.NotInstalled;

                    problemCode = problem;
                    if ((devStatus & (DN_DRIVER_LOADED | DN_STARTED)) != 0)
                        return VddDriverStatus.Ok;

                    if ((devStatus & DN_HAS_PROBLEM) != 0)
                    {
                        return problem switch
                        {
                            CM_PROB_NEED_RESTART => VddDriverStatus.RestartRequired,
                            CM_PROB_DISABLED or CM_PROB_HARDWARE_DISABLED => VddDriverStatus.Disabled,
                            CM_PROB_DISABLED_SERVICE => VddDriverStatus.DisabledService,
                            CM_PROB_FAILED_POST_START => VddDriverStatus.DriverError,
                            _ => VddDriverStatus.UnknownProblem,
                        };
                    }

                    return VddDriverStatus.Unknown;
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return status;
    }

    // ---------------------------------------------------------------------
    // Device handle
    // ---------------------------------------------------------------------

    public static IntPtr OpenDeviceHandle()
    {
        var interfaceGuid = AdapterInterfaceGuid;
        var devInfo = SetupDiGetClassDevsW(ref interfaceGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
            return IntPtr.Zero;

        try
        {
            var interfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (uint i = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref interfaceGuid, i, ref interfaceData); i++)
            {
                SetupDiGetDeviceInterfaceDetailW(devInfo, ref interfaceData, IntPtr.Zero, 0, out var required, IntPtr.Zero);
                if (required == 0) continue;

                var detail = Marshal.AllocHGlobal((int)required);
                try
                {
                    // cbSize is 8 on 64-bit and 6 on 32-bit; the path always starts at offset 4.
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref interfaceData, detail, required, out _, IntPtr.Zero))
                        continue;

                    var path = Marshal.PtrToStringUni(detail + 4);
                    if (string.IsNullOrEmpty(path)) continue;

                    var handle = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED | FILE_FLAG_WRITE_THROUGH,
                        IntPtr.Zero);
                    if (IsValidHandle(handle))
                        return handle;
                }
                finally
                {
                    Marshal.FreeHGlobal(detail);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return IntPtr.Zero;
    }

    public static bool IsValidHandle(IntPtr handle) => handle != IntPtr.Zero && handle != new IntPtr(-1);

    public static void CloseDeviceHandle(IntPtr handle)
    {
        if (IsValidHandle(handle)) CloseHandle(handle);
    }

    // ---------------------------------------------------------------------
    // Core IOCTLs
    // ---------------------------------------------------------------------

    /// <summary>Returns the raw IOCTL result, or null when the call failed / timed out.</summary>
    public static int? IoControl(IntPtr handle, uint code, byte[]? input = null, int timeoutMs = 1000)
    {
        if (!IsValidHandle(handle)) return null;

        var inPtr = Marshal.AllocHGlobal(32);
        var outPtr = Marshal.AllocHGlobal(4);
        var overlapped = default(OVERLAPPED);
        var evt = IntPtr.Zero;
        try
        {
            Marshal.Copy(new byte[32], 0, inPtr, 32);
            if (input is { Length: > 0 })
                Marshal.Copy(input, 0, inPtr, Math.Min(input.Length, 32));
            Marshal.WriteInt32(outPtr, 0);

            evt = CreateEventW(IntPtr.Zero, true, false, null);
            if (evt == IntPtr.Zero) return null;
            overlapped.hEvent = evt;

            // Per the VDD reference: always poll the OVERLAPPED result, even if
            // DeviceIoControl itself returned FALSE.
            DeviceIoControl(handle, code, inPtr, 32, outPtr, 4, IntPtr.Zero, ref overlapped);
            var ok = GetOverlappedResultEx(handle, ref overlapped, out _, (uint)timeoutMs, false);
            if (!ok)
            {
                // Never let the kernel write into freed stack/heap memory later.
                CancelIoEx(handle, ref overlapped);
                GetOverlappedResult(handle, ref overlapped, out _, true);
                return null;
            }

            return Marshal.ReadInt32(outPtr);
        }
        finally
        {
            if (evt != IntPtr.Zero) CloseHandle(evt);
            Marshal.FreeHGlobal(inPtr);
            Marshal.FreeHGlobal(outPtr);
        }
    }

    public static string? QueryVersion(IntPtr handle)
    {
        var raw = IoControl(handle, IoctlVersion, null, 1000);
        if (raw is not int v || v < 0) return null;
        return v > 0xFFFF ? $"{(v >> 16) & 0xFFFF}.{v & 0xFFFF}" : $"0.{v}";
    }

    public static bool Update(IntPtr handle) => IoControl(handle, IoctlUpdate, null, 1000) != null;

    /// <summary>Creates a virtual monitor and returns its driver index (0-15), or null on failure.</summary>
    public static int? AddDisplay(IntPtr handle)
    {
        var result = IoControl(handle, IoctlAdd, null, AddRemoveTimeoutMs);
        if (result == null) return null;
        Update(handle);
        return result;
    }

    public static bool RemoveDisplay(IntPtr handle, int index)
    {
        // Input buffer: byte 0 reserved, bytes 1..4 = little-endian uint32 index.
        var input = new byte[32];
        input[1] = (byte)(index & 0xFF);
        input[2] = (byte)((index >> 8) & 0xFF);
        input[3] = (byte)((index >> 16) & 0xFF);
        input[4] = (byte)((index >> 24) & 0xFF);
        var ok = IoControl(handle, IoctlRemove, input, AddRemoveTimeoutMs) != null;
        Update(handle);
        return ok;
    }

    // ---------------------------------------------------------------------
    // Native interop
    // ---------------------------------------------------------------------

    private const uint DIGCF_PRESENT = 0x2;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;
    private const uint SPDRP_HARDWAREID = 0x1; // SPDRP_DEVICEDESC is 0x0, hardware IDs are 0x1
    private const uint REG_SZ = 1;
    private const uint REG_MULTI_SZ = 7;

    private const uint DN_DRIVER_LOADED = 0x2;
    private const uint DN_STARTED = 0x8;
    private const uint DN_HAS_PROBLEM = 0x400;

    private const uint CM_PROB_NEED_RESTART = 0x0E;
    private const uint CM_PROB_DISABLED = 0x16;
    private const uint CM_PROB_HARDWARE_DISABLED = 0x1D;
    private const uint CM_PROB_FAILED_POST_START = 0x2B;
    private const uint CM_PROB_DISABLED_SERVICE = 0x35;
    private const int CR_SUCCESS = 0;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OVERLAPPED
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr hEvent;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData,
        uint property, out uint propertyRegDataType, [Out] byte[] propertyBuffer, uint propertyBufferSize, out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid,
        uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr device, uint ioControlCode, IntPtr inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, IntPtr bytesReturned, ref OVERLAPPED overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResultEx(IntPtr device, ref OVERLAPPED overlapped, out uint bytesTransferred,
        uint milliseconds, [MarshalAs(UnmanagedType.Bool)] bool alertable);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOverlappedResult(IntPtr device, ref OVERLAPPED overlapped, out uint bytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(IntPtr device, ref OVERLAPPED overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateEventW(IntPtr securityAttributes, [MarshalAs(UnmanagedType.Bool)] bool manualReset,
        [MarshalAs(UnmanagedType.Bool)] bool initialState, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
