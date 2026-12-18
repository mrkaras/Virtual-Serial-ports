using System.Text.RegularExpressions;
using VirtualSerial.Ports;
using VirtualSerial.Protocol;

namespace VirtualSerial.Gui.Infrastructure;

/// <summary>An entry of a port combo box. The combo stores <see cref="Name"/>; the drop-down shows <see cref="Label"/>.</summary>
public sealed record PortOption(string Name, string Label)
{
    public override string ToString() => Name;
}

/// <summary>
/// Knows which COM names exist and which are taken, to offer free names for new virtual ports and existing
/// ports to open.
/// </summary>
public sealed partial class PortCatalog
{
    public const string RoleVirtual = "virtual";
    public const string RoleExisting = "existing";

    private readonly IReadOnlyList<PortInfo> _ports;
    private readonly string? _ownDeviceId;
    private readonly HashSet<string> _taken = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _own = new(StringComparer.OrdinalIgnoreCase);

    public PortCatalog(IReadOnlyList<PortInfo> ports, IReadOnlyList<DeviceInfo> devices, string? ownDeviceId)
    {
        _ports = ports;
        _ownDeviceId = string.IsNullOrEmpty(ownDeviceId) ? null : ownDeviceId;
        foreach (var p in ports)
        {
            var name = Normalize(p.Name);
            if (IsOwn(p)) _own.Add(name);
            else _taken.Add(name);
        }
        foreach (var d in devices)
        {
            bool own = _ownDeviceId is not null && d.Config.Id == _ownDeviceId;
            foreach (var vp in d.VirtualPorts)
            {
                if (own) _own.Add(Normalize(vp));
                else _taken.Add(Normalize(vp));
            }
        }
    }

    public static PortCatalog Empty { get; } = new([], [], null);

    private bool IsOwn(PortInfo p) =>
        _ownDeviceId is not null && p.Kind == "virtual" && p.OwnerDeviceId == _ownDeviceId;

    public static string Normalize(string name) => VirtualPortManager.NormalizePortName(name);

    /// <summary>True if the name is not used by any port or other device.</summary>
    public bool IsFree(string name) => !_taken.Contains(Normalize(name));

    /// <summary>Free COM names (COM1..COM99), excluding <paramref name="excluded"/> (e.g. other fields of the form).</summary>
    public IReadOnlyList<PortOption> FreeNames(IEnumerable<string> excluded, string? current)
    {
        var ex = new HashSet<string>(excluded.Where(s => !string.IsNullOrWhiteSpace(s)).Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var list = new List<PortOption>();
        string? cur = string.IsNullOrWhiteSpace(current) ? null : Normalize(current);
        if (cur is not null)
        {
            string label = _own.Contains(cur) ? "this device"
                : _taken.Contains(cur) ? "already in use!"
                : "free";
            list.Add(new PortOption(cur, $"{cur} — {label}"));
        }
        for (int i = 1; i <= 99; i++)
        {
            var name = "COM" + i;
            if (name == cur || ex.Contains(name) || _taken.Contains(name)) continue;
            list.Add(new PortOption(name, _own.Contains(name) ? $"{name} — this device" : $"{name} — free"));
        }
        return list;
    }

    /// <summary>Lowest free COM number >= 10 (falls back to lower numbers), or null if everything is taken.</summary>
    public string? FirstFree(IEnumerable<string> excluded)
    {
        var ex = new HashSet<string>(excluded.Where(s => !string.IsNullOrWhiteSpace(s)).Select(Normalize), StringComparer.OrdinalIgnoreCase);
        foreach (var i in Enumerable.Range(10, 90).Concat(Enumerable.Range(1, 9)))
        {
            var name = "COM" + i;
            if (!ex.Contains(name) && !_taken.Contains(name)) return name;
        }
        return null;
    }

    /// <summary>Ports that exist and can be opened: system ports and virtual ports of other devices (not left-overs).</summary>
    public IReadOnlyList<PortOption> ExistingPorts(string? current)
    {
        var list = new List<PortOption>();
        foreach (var p in _ports.OrderBy(p => SortKey(p.Name)))
        {
            if (p.Kind == "stale" || IsOwn(p)) continue;
            var name = Normalize(p.Name);
            string label = p.Kind == "virtual"
                ? $"{name} — virtual, {p.OwnerDeviceName ?? "another device"}"
                : $"{name} — {(string.IsNullOrWhiteSpace(p.Description) ? "existing port" : p.Description)}";
            list.Add(new PortOption(name, label));
        }
        if (!string.IsNullOrWhiteSpace(current))
        {
            var cur = Normalize(current);
            if (list.All(o => o.Name != cur)) list.Insert(0, new PortOption(cur, $"{cur} — not present now"));
        }
        return list;
    }

    public IReadOnlyList<PortOption> Options(string? role, IEnumerable<string> excluded, string? current) =>
        role == RoleExisting ? ExistingPorts(current) : FreeNames(excluded, current);

    private static (int, string) SortKey(string name)
    {
        var m = ComNumber().Match(name);
        return m.Success ? (int.Parse(m.Groups[1].Value), "") : (int.MaxValue, name);
    }

    [GeneratedRegex(@"^(?:\\\\\.\\)?COM(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ComNumber();
}
