using System.Globalization;
using VirtualSerial.Serial;

namespace VirtualSerial.Devices;

/// <summary>Persisted definition of a device. Settings are string key/values described by the device type's fields.</summary>
public sealed class DeviceConfig
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public DeviceConfig Clone() => new()
    {
        Id = Id, Type = Type, Name = Name, Enabled = Enabled,
        Settings = new Dictionary<string, string>(Settings, StringComparer.OrdinalIgnoreCase),
    };

    public string Get(string key, string fallback = "") =>
        Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;

    public string Require(string key) =>
        Settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim()
            : throw new ArgumentException($"'{key}' is required");

    public int GetInt(string key, int fallback)
    {
        var s = Get(key);
        if (s.Length == 0) return fallback;
        return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v : throw new ArgumentException($"'{key}' must be a number");
    }

    public bool GetBool(string key, bool fallback)
    {
        var s = Get(key);
        if (s.Length == 0) return fallback;
        return s.ToLowerInvariant() switch
        {
            "true" or "yes" or "1" or "on" => true,
            "false" or "no" or "0" or "off" => false,
            _ => throw new ArgumentException($"'{key}' must be true or false"),
        };
    }

    public T GetEnum<T>(string key, T fallback) where T : struct, Enum
    {
        var s = Get(key);
        if (s.Length == 0) return fallback;
        return Enum.TryParse<T>(s.Replace("-", "").Replace("_", ""), ignoreCase: true, out var v)
            ? v : throw new ArgumentException($"'{key}': unknown value '{s}'");
    }

    /// <summary>Reads the serial settings group "{prefix}Baud", "{prefix}Format", "{prefix}Flow".</summary>
    public SerialSettings GetSerial(string prefix)
    {
        var baud = GetInt(prefix + "Baud", 9600);
        var format = Get(prefix + "Format", "8N1");
        var s = SerialSettings.Parse($"{baud} {format}");
        var flow = Get(prefix + "Flow", "none").ToLowerInvariant() switch
        {
            "rtscts" or "hardware" or "rts/cts" => FlowControl.RtsCts,
            "dtrdsr" or "dtr/dsr" => FlowControl.DtrDsr,
            "xonxoff" or "software" or "xon/xoff" => FlowControl.XonXoff,
            "none" or "" => FlowControl.None,
            var other => throw new ArgumentException($"'{prefix}Flow': unknown flow control '{other}'"),
        };
        return s with { FlowControl = flow };
    }
}

/// <summary>EndpointList: multi-line text, one <see cref="EndpointSpec"/> per line.</summary>
public enum FieldKind { Text, Number, Bool, Choice, PortName, PortList, FilePath, EndpointList }

/// <summary>Describes one setting of a device type, for building forms and validating input.</summary>
public sealed record FieldDescriptor(
    string Key,
    string Label,
    FieldKind Kind,
    string Default = "",
    string[]? Choices = null,
    string Help = "",
    bool Required = false,
    /// <summary>Only relevant when another field has a given value, e.g. "portMode=existing".</summary>
    string? VisibleWhen = null,
    /// <summary>
    /// For port fields: "virtual" (a new port name is needed), "existing" (pick a port that exists), or null:
    /// decided by the sibling field "{Key}Mode".
    /// </summary>
    string? PortRole = null);

public sealed record DeviceTypeDescriptor(string Id, string DisplayName, string Description, IReadOnlyList<FieldDescriptor> Fields);
