using System.Runtime.InteropServices;

namespace VirtualSerial.Native;

internal static class SetupApi
{
    public const uint DICD_GENERATE_ID = 0x1;
    public const uint DIF_REGISTERDEVICE = 0x19;
    public const uint DIF_PROPERTYCHANGE = 0x12;
    public const uint DIGCF_PRESENT = 0x2;
    public const uint SPDRP_HARDWAREID = 0x1;
    public const uint SPDRP_FRIENDLYNAME = 0xC;
    public const uint DICS_FLAG_GLOBAL = 0x1;
    public const uint DIREG_DEV = 0x1;
    public const int KEY_READ = 0x20019;
    public const int KEY_ALL_ACCESS = 0xF003F;
    public const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
    public const int ERROR_NO_MORE_ITEMS = 259;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;
    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;

        public static SP_DEVINFO_DATA Create() => new() { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwnd);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwnd, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid classGuid,
        string? description, IntPtr hwnd, uint flags, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
        uint property, byte[] buffer, uint size);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
        uint property, out uint regType, byte[]? buffer, uint size, out uint required);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr SetupDiCreateDevRegKeyW(IntPtr set, ref SP_DEVINFO_DATA data, uint scope,
        uint hwProfile, uint keyType, IntPtr infHandle, string? infSection);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, uint scope,
        uint hwProfile, uint keyType, int access);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref SP_DEVINFO_DATA data,
        char[] buffer, int size, out int required);

    [DllImport("newdev.dll", SetLastError = true)]
    public static extern bool DiInstallDevice(IntPtr hwnd, IntPtr set, ref SP_DEVINFO_DATA data,
        IntPtr driverInfo, uint flags, out bool needReboot);

    [DllImport("newdev.dll", SetLastError = true)]
    public static extern bool DiUninstallDevice(IntPtr hwnd, IntPtr set, ref SP_DEVINFO_DATA data,
        uint flags, out bool needReboot);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_Interface_List_SizeW(out int length, ref Guid interfaceClass,
        string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_Interface_ListW(ref Guid interfaceClass, string? deviceId,
        char[] buffer, int length, uint flags);

    [DllImport("advapi32.dll")]
    public static extern int RegCloseKey(IntPtr key);

    public const uint DIGCF_ALLCLASSES = 0x4;
    public const uint SPDRP_PHYSICAL_DEVICE_OBJECT_NAME = 0xE;
    public const uint CM_REMOVE_NO_RESTART = 0x2;
    public const int CR_SUCCESS = 0;
    public const int CR_REMOVE_VETOED = 0x17;

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
    public static extern IntPtr SetupDiGetClassDevsAllW(IntPtr classGuid, string? enumerator, IntPtr hwnd, uint flags);

    /// <summary>Asks the device's drivers and open handles whether it may be removed; removes it if nobody vetoes.</summary>
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    public static extern int CM_Query_And_Remove_SubTreeW(uint devInst, out int vetoType,
        [Out] char[]? vetoName, int vetoNameLength, uint flags);

    // ---- COM name arbiter (msports.dll) ----
    [DllImport("msports.dll")]
    public static extern int ComDBOpen(out IntPtr db);

    [DllImport("msports.dll")]
    public static extern int ComDBClose(IntPtr db);

    [DllImport("msports.dll")]
    public static extern int ComDBClaimPort(IntPtr db, uint port, bool forced, out bool forcedResult);

    [DllImport("msports.dll")]
    public static extern int ComDBReleasePort(IntPtr db, uint port);

    public static byte[] MultiSz(params string[] values)
    {
        var s = string.Join('\0', values) + "\0\0";
        return System.Text.Encoding.Unicode.GetBytes(s);
    }

    public static string[] ParseMultiSz(byte[] buffer, int length)
    {
        var s = System.Text.Encoding.Unicode.GetString(buffer, 0, length);
        return s.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
