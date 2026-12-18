using System.Text;

namespace VirtualSerial.Monitoring;

public enum MonitorKind
{
    /// <summary>Bytes moved from <see cref="MonitorEvent.Source"/> to <see cref="MonitorEvent.Target"/>.</summary>
    Data,
    /// <summary>Control lines reported by an endpoint changed.</summary>
    Lines,
    /// <summary>Baud rate / framing requested by an endpoint changed.</summary>
    Settings,
    /// <summary>Connection or status information.</summary>
    Info,
    Error,
}

public sealed record MonitorEvent(
    DateTime Time,
    string DeviceId,
    string DeviceName,
    MonitorKind Kind,
    string Source,
    string? Target,
    byte[]? Data,
    string? Text)
{
    public string Format()
    {
        var t = Time.ToLocalTime().ToString("HH:mm:ss.fff");
        return Kind switch
        {
            MonitorKind.Data => $"{t} [{DeviceName}] {Source} -> {Target} ({Data!.Length}) {Hex(Data)} | {Ascii(Data)}",
            _ => $"{t} [{DeviceName}] {Kind.ToString().ToUpperInvariant()} {Source}: {Text}",
        };
    }

    public static string Hex(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length * 3);
        foreach (var b in data) sb.Append(b.ToString("X2")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    public static string Ascii(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder(data.Length);
        foreach (var b in data) sb.Append(b is >= 32 and < 127 ? (char)b : '.');
        return sb.ToString();
    }
}

/// <summary>Engine-wide fan-out point for monitor events.</summary>
public sealed class MonitorHub
{
    public event Action<MonitorEvent>? Event;

    public void Publish(MonitorEvent e)
    {
        var handlers = Event;
        if (handlers is null) return;
        foreach (Action<MonitorEvent> h in handlers.GetInvocationList())
        {
            try { h(e); } catch { /* a broken subscriber must not stop the data path */ }
        }
    }
}

/// <summary>Appends monitor events of one device to a text log file.</summary>
public sealed class MonitorLogWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly object _lock = new();

    public MonitorLogWriter(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
    }

    public void Write(MonitorEvent e)
    {
        lock (_lock) _writer.WriteLine(e.Format());
    }

    public void Dispose()
    {
        lock (_lock) _writer.Dispose();
    }
}
