using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using VirtualSerial.Native;
using static VirtualSerial.Native.SetupApi;

namespace VirtualSerial.Ports;

/// <summary>A virtual port device node created by this software.</summary>
public sealed record VirtualPortNode(string PortName, string InstanceId, bool Present);

/// <summary>
/// Creates and removes the root-enumerated device nodes that back virtual COM ports.
/// Requires administrator rights and the vsport driver package in the driver store.
/// </summary>
public sealed class VirtualPortManager
{
    private static readonly object s_lock = new();

    public static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>True if the vsport driver package appears in the driver store.</summary>
    public static bool IsDriverStaged()
    {
        try
        {
            var repo = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "DriverStore", "FileRepository");
            return Directory.Exists(repo) && Directory.EnumerateDirectories(repo, "vsport.inf_*").Any();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Lists every vsport device node, present or not.</summary>
    public IReadOnlyList<VirtualPortNode> List()
    {
        var result = new List<VirtualPortNode>();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Enumerate(DIGCF_PRESENT, (set, data) => { present.Add(InstanceId(set, ref data)); return false; });
        Enumerate(0, (set, data) =>
        {
            var id = InstanceId(set, ref data);
            result.Add(new VirtualPortNode(ReadPortName(set, ref data) ?? "?", id, present.Contains(id)));
            return false;
        });
        return result;
    }

    /// <summary>
    /// Ensures a device node for <paramref name="portName"/> exists and has the driver installed.
    /// Returns the device instance ID.
    /// </summary>
    public string EnsurePort(string portName)
    {
        portName = NormalizePortName(portName);
        lock (s_lock)
        {
            var existing = List().FirstOrDefault(n => n.PortName.Equals(portName, StringComparison.OrdinalIgnoreCase));
            if (existing is { Present: true }) return existing.InstanceId;
            if (existing is not null) RemoveByInstanceId(existing.InstanceId);

            if (!IsAdministrator())
                throw new UnauthorizedAccessException("Creating virtual ports requires administrator rights (run the VirtualSerial service, or run elevated).");
            if (PortNameInUse(portName))
                throw new InvalidOperationException($"{portName} is already used by another device.");

            return Create(portName);
        }
    }

    public void RemovePort(string portName)
    {
        portName = NormalizePortName(portName);
        lock (s_lock)
        {
            foreach (var n in List().Where(n => n.PortName.Equals(portName, StringComparison.OrdinalIgnoreCase)))
                RemoveByInstanceId(n.InstanceId);
        }
    }

    /// <summary>Removes all vsport device nodes except the given port names.</summary>
    public void RemoveAllExcept(IEnumerable<string> keep)
    {
        var set = new HashSet<string>(keep.Select(NormalizePortName), StringComparer.OrdinalIgnoreCase);
        lock (s_lock)
        {
            foreach (var n in List().Where(n => !set.Contains(n.PortName)))
                RemoveByInstanceId(n.InstanceId);
        }
    }

    /// <summary>Waits until the control interface of a device is available and returns its path.</summary>
    public async Task<string> WaitForControlInterfaceAsync(string instanceId, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var path = GetInterfacePaths(DriverProtocol.ControlInterface, instanceId).FirstOrDefault();
            if (path is not null) return path;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Driver did not start for {instanceId}. Is the vsport driver installed and trusted? See docs/DRIVER.md.");
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }

    public static string NormalizePortName(string name)
    {
        name = name.Trim();
        if (name.StartsWith(@"\\.\", StringComparison.Ordinal)) name = name[4..];
        return name.ToUpperInvariant();
    }

    /// <summary>All COM port names currently known to Windows (SERIALCOMM).</summary>
    public static IReadOnlyList<string> GetSystemPortNames()
    {
        var names = new List<string>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
            if (key is not null)
                foreach (var v in key.GetValueNames())
                    if (key.GetValue(v) is string s) names.Add(s);
        }
        catch { /* ignore */ }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(PortSortKey).ToList();
    }

    public static int PortSortKey(string name) =>
        name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(3), out var n) ? n : int.MaxValue;

    private static bool PortNameInUse(string portName) =>
        GetSystemPortNames().Any(n => n.Equals(portName, StringComparison.OrdinalIgnoreCase));

    private string Create(string portName)
    {
        var cls = DriverProtocol.PortsClass;
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == INVALID_HANDLE_VALUE) throw Win32.LastError("SetupDiCreateDeviceInfoList");
        try
        {
            var data = SP_DEVINFO_DATA.Create();
            if (!SetupDiCreateDeviceInfoW(set, "Ports", ref cls, "Virtual Serial Port", IntPtr.Zero, DICD_GENERATE_ID, ref data))
                throw Win32.LastError("SetupDiCreateDeviceInfo");
            var hwid = MultiSz(DriverProtocol.HardwareId);
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, hwid, (uint)hwid.Length))
                throw Win32.LastError("Setting hardware ID");
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                throw Win32.LastError("Registering device");

            var instanceId = InstanceId(set, ref data);
            try
            {
                WritePortName(set, ref data, portName, setPortName: true);
                SetFriendlyName(set, ref data, portName);

                if (!DiInstallDevice(IntPtr.Zero, set, ref data, IntPtr.Zero, 0, out _))
                {
                    var err = Marshal.GetLastPInvokeError();
                    throw new Win32Exception(err,
                        $"Installing the vsport driver on the new device failed ({new Win32Exception(err).Message}). " +
                        "Install the driver first: scripts\\install-driver.ps1");
                }

                // The Ports class installer may have assigned its own COM number; restore ours.
                string? assigned = ReadValue(set, ref data, "PortName");
                if (assigned is not null && !assigned.Equals(portName, StringComparison.OrdinalIgnoreCase))
                    ReleaseComNumber(assigned);
                WritePortName(set, ref data, portName, setPortName: true);
                SetFriendlyName(set, ref data, portName);
                ClaimComNumber(portName);
                return instanceId;
            }
            catch
            {
                DiUninstallDevice(IntPtr.Zero, set, ref data, 0, out _);
                throw;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private void RemoveByInstanceId(string instanceId)
    {
        Enumerate(0, (set, data) =>
        {
            if (!InstanceId(set, ref data).Equals(instanceId, StringComparison.OrdinalIgnoreCase)) return false;
            var name = ReadPortName(set, ref data);
            if (!DiUninstallDevice(IntPtr.Zero, set, ref data, 0, out _))
                throw Win32.LastError($"Removing {instanceId}");
            if (name is not null) ReleaseComNumber(name);
            return true;
        });
    }

    private static void Enumerate(uint flags, Func<IntPtr, SP_DEVINFO_DATA, bool> visit)
    {
        var cls = DriverProtocol.PortsClass;
        IntPtr set = SetupDiGetClassDevsW(ref cls, null, IntPtr.Zero, flags);
        if (set == INVALID_HANDLE_VALUE) throw Win32.LastError("SetupDiGetClassDevs");
        try
        {
            for (uint i = 0; ; i++)
            {
                var data = SP_DEVINFO_DATA.Create();
                if (!SetupDiEnumDeviceInfo(set, i, ref data)) break;
                if (!HasOurHardwareId(set, ref data)) continue;
                if (visit(set, data)) break;
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    private static bool HasOurHardwareId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var buf = new byte[1024];
        if (!SetupDiGetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, out _, buf, (uint)buf.Length, out var req))
            return false;
        return ParseMultiSz(buf, (int)Math.Min(req, (uint)buf.Length))
            .Any(h => h.Equals(DriverProtocol.HardwareId, StringComparison.OrdinalIgnoreCase));
    }

    private static string InstanceId(IntPtr set, ref SP_DEVINFO_DATA data)
    {
        var buf = new char[512];
        if (!SetupDiGetDeviceInstanceIdW(set, ref data, buf, buf.Length, out var req))
            throw Win32.LastError("SetupDiGetDeviceInstanceId");
        return new string(buf, 0, Math.Max(0, req - 1));
    }

    private static string? ReadPortName(IntPtr set, ref SP_DEVINFO_DATA data) =>
        ReadValue(set, ref data, DriverProtocol.PortNameValue) ?? ReadValue(set, ref data, "PortName");

    private static string? ReadValue(IntPtr set, ref SP_DEVINFO_DATA data, string name)
    {
        IntPtr h = SetupDiOpenDevRegKey(set, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DEV, KEY_READ);
        if (h == INVALID_HANDLE_VALUE || h == IntPtr.Zero) return null;
        using var key = RegistryKey.FromHandle(new SafeRegistryHandle(h, ownsHandle: true));
        return key.GetValue(name) as string;
    }

    private static void WritePortName(IntPtr set, ref SP_DEVINFO_DATA data, string portName, bool setPortName)
    {
        IntPtr h = SetupDiCreateDevRegKeyW(set, ref data, DICS_FLAG_GLOBAL, 0, DIREG_DEV, IntPtr.Zero, null);
        if (h == INVALID_HANDLE_VALUE || h == IntPtr.Zero) throw Win32.LastError("Opening device parameters key");
        using var key = RegistryKey.FromHandle(new SafeRegistryHandle(h, ownsHandle: true));
        key.SetValue(DriverProtocol.PortNameValue, portName, RegistryValueKind.String);
        if (setPortName) key.SetValue("PortName", portName, RegistryValueKind.String);
    }

    private static void SetFriendlyName(IntPtr set, ref SP_DEVINFO_DATA data, string portName)
    {
        var bytes = System.Text.Encoding.Unicode.GetBytes($"Virtual Serial Port ({portName})\0");
        SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_FRIENDLYNAME, bytes, (uint)bytes.Length);
    }

    private static void ClaimComNumber(string portName) => WithComDb(portName, (db, n) => ComDBClaimPort(db, n, true, out _));
    private static void ReleaseComNumber(string portName) => WithComDb(portName, ComDBReleasePort);

    private static void WithComDb(string portName, Func<IntPtr, uint, int> action)
    {
        if (!portName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || !uint.TryParse(portName.AsSpan(3), out var n)) return;
        try
        {
            if (ComDBOpen(out var db) != 0) return;
            try { action(db, n); } finally { ComDBClose(db); }
        }
        catch { /* the arbiter is advisory */ }
    }

    internal static IReadOnlyList<string> GetInterfacePaths(Guid iface, string? instanceId)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out var len, ref iface, instanceId, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != 0 || len <= 1)
                return [];
            var buf = new char[len];
            int cr = CM_Get_Device_Interface_ListW(ref iface, instanceId, buf, len, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr == 0x1A /* CR_BUFFER_SMALL */) continue;
            if (cr != 0) return [];
            return new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
        return [];
    }
}
