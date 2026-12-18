using System.Text.Json;
using System.Text.Json.Serialization;
using VirtualSerial.Devices;

namespace VirtualSerial.Protocol;

/// <summary>
/// Control protocol between the engine host (service) and its clients (GUI, CLI).
/// Transport: named pipe <see cref="PipeName"/>, one JSON object per line (UTF-8).
/// Client sends <see cref="Request"/>; host answers with <see cref="Response"/> carrying the same id,
/// and pushes <see cref="Notification"/>s for subscribed events.
/// </summary>
public static class ControlProtocol
{
    public const string PipeName = "VirtualSerial.Control";
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static class Methods
    {
        public const string GetInfo = "getInfo";               // -> HostInfo
        public const string ListTypes = "listTypes";           // -> DeviceTypeDescriptor[]
        public const string ListDevices = "listDevices";       // -> DeviceInfo[]
        public const string CreateDevice = "createDevice";     // DeviceConfig (+ "start": bool) -> DeviceInfo
        public const string UpdateDevice = "updateDevice";     // DeviceConfig -> DeviceInfo
        public const string DeleteDevice = "deleteDevice";     // { id }
        public const string StartDevice = "startDevice";       // { id } -> DeviceInfo
        public const string StopDevice = "stopDevice";         // { id } -> DeviceInfo
        public const string ListPorts = "listPorts";           // -> PortInfo[]
        public const string Subscribe = "subscribe";           // SubscribeParams
        public const string Unsubscribe = "unsubscribe";
        public const string ExportConfig = "exportConfig";     // -> DeviceConfig[]
        public const string ImportConfig = "importConfig";     // { devices: DeviceConfig[], replace: bool }
        public const string CleanupPorts = "cleanupPorts";     // -> PortCleanupInfo[] (removes virtual ports no device owns)
        public const string SendData = "sendData";             // SendDataParams: write bytes to one endpoint of a running device
    }

    public static class Events
    {
        public const string Monitor = "monitor";               // MonitorEventDto
        public const string Device = "device";                 // DeviceInfo
        public const string DeviceRemoved = "deviceRemoved";   // { id }
    }
}

public sealed class Request
{
    public long Id { get; set; }
    public string Method { get; set; } = "";
    public JsonElement? Params { get; set; }
}

public sealed class Response
{
    public long Id { get; set; }
    public JsonElement? Result { get; set; }
    public string? Error { get; set; }
}

public sealed class Notification
{
    public string Event { get; set; } = "";
    public JsonElement? Data { get; set; }
}

public sealed class HostInfo
{
    public int ProtocolVersion { get; set; } = ControlProtocol.Version;
    public string Version { get; set; } = "";
    public bool IsAdministrator { get; set; }
    public bool DriverStaged { get; set; }
    public string ConfigPath { get; set; } = "";
    public int DeviceCount { get; set; }
}

public sealed class EndpointInfo
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Active { get; set; }
    public string Lines { get; set; } = "";
    public string? Settings { get; set; }
}

public sealed class DeviceInfo
{
    public DeviceConfig Config { get; set; } = new();
    public string State { get; set; } = "";
    public string? Error { get; set; }
    public string Summary { get; set; } = "";
    public List<string> VirtualPorts { get; set; } = new();
    public long BytesFromPrimary { get; set; }
    public long BytesToPrimary { get; set; }
    public DateTime? StartedAt { get; set; }
    public List<EndpointInfo> Endpoints { get; set; } = new();
}

public sealed class PortInfo
{
    public string Name { get; set; } = "";
    /// <summary>"virtual" (owned by a device), "stale" (left-over virtual port no device owns), or "system" (any other port).</summary>
    public string Kind { get; set; } = "";
    public string? OwnerDeviceId { get; set; }
    public string? OwnerDeviceName { get; set; }
    /// <summary>Human readable description, e.g. the device name in Device Manager.</summary>
    public string? Description { get; set; }
}

public sealed class PortCleanupInfo
{
    public string PortName { get; set; } = "";
    /// <summary>"removed", "inUse" or "failed".</summary>
    public string Result { get; set; } = "";
    public string? Detail { get; set; }
}

public sealed class SendDataParams
{
    public string Id { get; set; } = "";
    /// <summary>Endpoint name as listed in <see cref="DeviceInfo.Endpoints"/>. Empty = the device's first endpoint.</summary>
    public string? Endpoint { get; set; }
    public byte[] Data { get; set; } = [];
}

public sealed class SubscribeParams
{
    /// <summary>Monitor events of these devices (null/empty = all devices).</summary>
    public List<string>? DeviceIds { get; set; }
    /// <summary>Receive traffic/line monitor events.</summary>
    public bool Monitor { get; set; }
    /// <summary>Receive device state changes.</summary>
    public bool Devices { get; set; }
}

public sealed class IdParams
{
    public string Id { get; set; } = "";
}

public sealed class CreateDeviceParams
{
    public DeviceConfig Device { get; set; } = new();
    public bool Start { get; set; } = true;
}

public sealed class ImportParams
{
    public List<DeviceConfig> Devices { get; set; } = new();
    public bool Replace { get; set; }
}

public sealed class MonitorEventDto
{
    public DateTime Time { get; set; }
    public string DeviceId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public Monitoring.MonitorKind Kind { get; set; }
    public string Source { get; set; } = "";
    public string? Target { get; set; }
    public byte[]? Data { get; set; }   // base64 in JSON
    public string? Text { get; set; }

    public static MonitorEventDto From(Monitoring.MonitorEvent e) => new()
    {
        Time = e.Time, DeviceId = e.DeviceId, DeviceName = e.DeviceName, Kind = e.Kind,
        Source = e.Source, Target = e.Target, Data = e.Data, Text = e.Text,
    };

    public Monitoring.MonitorEvent ToEvent() => new(Time, DeviceId, DeviceName, Kind, Source, Target, Data, Text);
}
