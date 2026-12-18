using System.Net;
using VirtualSerial.Endpoints;
using VirtualSerial.Network;
using VirtualSerial.Ports;
using VirtualSerial.Routing;
using static VirtualSerial.Devices.FieldKind;

namespace VirtualSerial.Devices;

/// <summary>Services available to devices while they are built.</summary>
public sealed class DeviceContext
{
    public required VirtualPortManager Ports { get; init; }

    /// <summary>
    /// Optional resolver for port mode "memory" (used by tests and embedding hosts):
    /// returns an endpoint for a port name.
    /// </summary>
    public Func<string, Endpoint>? MemoryPorts { get; init; }
}

/// <summary>The endpoints and routing a device needs while running.</summary>
public sealed record DeviceLayout(Endpoint Primary, IReadOnlyList<Endpoint> Members, JunctionOptions Options);

public sealed class DeviceType
{
    public required DeviceTypeDescriptor Descriptor { get; init; }
    public required Func<DeviceConfig, DeviceContext, DeviceLayout> Build { get; init; }
    public required Func<DeviceConfig, IEnumerable<string>> VirtualPorts { get; init; }
    public required Func<DeviceConfig, string> Summarize { get; init; }
    public string Id => Descriptor.Id;
}

/// <summary>Registry of device types (modelled after the devices of VSPE).</summary>
public static class DeviceTypes
{
    private static readonly string[] PortModes = ["virtual", "existing"];
    private static readonly string[] Flows = ["none", "rtscts", "dtrdsr", "xonxoff"];
    private static readonly string[] SignalModes = ["auto", "nullmodem", "straight", "none"];
    private static readonly string[] Protocols = ["raw", "telnet", "rfc2217"];

    public static IReadOnlyList<DeviceType> All { get; } =
    [
        Connector(), Pair(), Splitter(), Mapper(), Bridge(), Hub(), TcpServer(), TcpClient(), Udp(), Pipe(),
    ];

    public static DeviceType Get(string id) =>
        All.FirstOrDefault(t => t.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown device type '{id}'. Known: {string.Join(", ", All.Select(t => t.Id))}");

    // ------------------------------------------------------------------ helpers

    private static FieldDescriptor LogField() =>
        new("logFile", "Log file", FilePath, Help: "Optional. Append all traffic of this device to a text file.");

    private static IEnumerable<FieldDescriptor> PortGroup(string prefix, string label, string defaultMode)
    {
        yield return new(prefix, label, PortName, Required: true, Help: "e.g. COM10");
        yield return new(prefix + "Mode", label + " type", Choice, defaultMode, PortModes,
            "virtual: create a new virtual port. existing: open a port that already exists (hardware, USB or another virtual port).");
        foreach (var f in SerialGroup(prefix, label, $"{prefix}Mode=existing")) yield return f;
    }

    private static IEnumerable<FieldDescriptor> SerialGroup(string prefix, string label, string? visibleWhen)
    {
        yield return new(prefix + "Baud", label + " baud rate", Number, "9600", VisibleWhen: visibleWhen);
        yield return new(prefix + "Format", label + " data format", Choice, "8N1",
            ["8N1", "8E1", "8O1", "8N2", "7E1", "7O1", "7N1", "7E2"], VisibleWhen: visibleWhen);
        yield return new(prefix + "Flow", label + " flow control", Choice, "none", Flows, VisibleWhen: visibleWhen);
    }

    private static bool IsVirtual(DeviceConfig c, string prefix) =>
        c.Get(prefix + "Mode", "virtual").Equals("virtual", StringComparison.OrdinalIgnoreCase);

    private static Endpoint MakePort(DeviceConfig c, DeviceContext ctx, string prefix)
    {
        var name = c.Require(prefix);
        var mode = c.Get(prefix + "Mode", "virtual").ToLowerInvariant();
        return mode switch
        {
            "virtual" => new VirtualPortEndpoint(name, ctx.Ports),
            "existing" => new SerialPortEndpoint(name, c.GetSerial(prefix)),
            "memory" when ctx.MemoryPorts is not null => ctx.MemoryPorts(name),
            _ => throw new ArgumentException($"'{prefix}Mode': unknown port type '{mode}'"),
        };
    }

    private static IEnumerable<string> VirtualIn(DeviceConfig c, params string[] prefixes) =>
        prefixes.Where(p => IsVirtual(c, p) && c.Get(p).Length > 0).Select(p => VirtualPortManager.NormalizePortName(c.Get(p)));

    private static string PortText(DeviceConfig c, string prefix) =>
        c.Get(prefix, "?") + (IsVirtual(c, prefix) ? "" : " (existing)");

    private static IReadOnlyList<string> PortList(string text) =>
        text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(VirtualPortManager.NormalizePortName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static NetProtocol ProtocolOf(DeviceConfig c) => c.GetEnum("protocol", NetProtocol.Raw);

    // ------------------------------------------------------------------ types

    private static DeviceType Connector() => new()
    {
        Descriptor = new("connector", "Connector",
            "A single virtual COM port. Loopback echoes everything back (DTR->DSR/DCD, RTS->CTS); discard swallows the data.",
            [
                new("port", "Virtual port", PortName, Required: true, Help: "e.g. COM10", PortRole: "virtual"),
                new("mode", "Behaviour", Choice, "loopback", ["loopback", "discard"]),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            new VirtualPortEndpoint(c.Require("port"), ctx.Ports),
            [c.Get("mode", "loopback").Equals("discard", StringComparison.OrdinalIgnoreCase)
                ? new SinkEndpoint() : new LoopbackEndpoint()],
            new JunctionOptions { Signals = SignalMode.Auto }),
        VirtualPorts = c => [VirtualPortManager.NormalizePortName(c.Get("port"))],
        Summarize = c => $"{c.Get("port", "?")} ({c.Get("mode", "loopback")})",
    };

    private static DeviceType Pair() => new()
    {
        Descriptor = new("pair", "Pair",
            "Two virtual COM ports connected to each other by a virtual null-modem cable. Whatever one application writes, the other reads.",
            [
                new("portA", "First port", PortName, Required: true, Help: "e.g. COM10", PortRole: "virtual"),
                new("portB", "Second port", PortName, Required: true, Help: "e.g. COM11", PortRole: "virtual"),
                new("signals", "Line wiring", Choice, "auto", SignalModes, "auto = null modem (DTR->DSR+DCD, RTS->CTS)"),
                new("emulateBaud", "Emulate baud rate", Bool, "false", Help: "Throttle data to the baud rate the applications set."),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            new VirtualPortEndpoint(c.Require("portA"), ctx.Ports),
            [new VirtualPortEndpoint(c.Require("portB"), ctx.Ports)],
            new JunctionOptions
            {
                Signals = c.GetEnum("signals", SignalMode.Auto),
                EmulateBaudRate = c.GetBool("emulateBaud", false),
                SettingsToMembers = false,
                SettingsToPrimary = false,
            }),
        VirtualPorts = c => [VirtualPortManager.NormalizePortName(c.Get("portA")), VirtualPortManager.NormalizePortName(c.Get("portB"))],
        Summarize = c => $"{c.Get("portA", "?")} <-> {c.Get("portB", "?")}",
    };

    private static DeviceType Splitter() => new()
    {
        Descriptor = new("splitter", "Splitter",
            "Shares one port among several applications. Data from the source goes to every virtual port; data from any virtual port goes to the source.",
            [
                .. PortGroup("source", "Source port", "existing"),
                new("ports", "Virtual ports", FieldKind.PortList, Required: true, Help: "Comma separated, e.g. COM20,COM21,COM22", PortRole: "virtual"),
                new("control", "Line/settings control", Choice, "first", ["first", "any"],
                    "first: only the first virtual port drives the source's DTR/RTS and baud rate. any: lines are OR-ed."),
                new("emulateBaud", "Emulate baud rate", Bool, "false"),
                LogField(),
            ]),
        Build = (c, ctx) =>
        {
            var members = PortList(c.Require("ports")).Select(p => (Endpoint)new VirtualPortEndpoint(p, ctx.Ports)).ToList();
            if (members.Count == 0) throw new ArgumentException("'ports' must list at least one port");
            bool first = !c.Get("control", "first").Equals("any", StringComparison.OrdinalIgnoreCase);
            return new DeviceLayout(MakePort(c, ctx, "source"), members, new JunctionOptions
            {
                Signals = SignalMode.Auto,
                FirstMemberControls = first,
                SettingsToPrimary = true,
                EmulateBaudRate = c.GetBool("emulateBaud", false),
            });
        },
        VirtualPorts = c => VirtualIn(c, "source").Concat(PortList(c.Get("ports"))),
        Summarize = c => $"{PortText(c, "source")} => {string.Join(", ", PortList(c.Get("ports")))}",
    };

    private static DeviceType Mapper() => new()
    {
        Descriptor = new("mapper", "Mapper / Spy",
            "Creates a virtual port that forwards everything, including baud rate and control lines, to an existing port. " +
            "Use it to give a device another COM number, or to monitor what an application exchanges with real hardware.",
            [
                new("port", "Virtual port", PortName, Required: true, Help: "The port applications open, e.g. COM30", PortRole: "virtual"),
                new("target", "Target port", PortName, Required: true, Help: "The existing port, e.g. COM3", PortRole: "existing"),
                .. SerialGroup("target", "Target (until the app sets it)", null),
                new("propagateSettings", "Follow application settings", Bool, "true",
                    Help: "Apply the baud rate / framing the application sets to the target port."),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            new VirtualPortEndpoint(c.Require("port"), ctx.Ports),
            [new SerialPortEndpoint(c.Require("target"), c.GetSerial("target"))],
            new JunctionOptions
            {
                Signals = SignalMode.Auto,
                SettingsToMembers = c.GetBool("propagateSettings", true),
                SettingsToPrimary = false,
            }),
        VirtualPorts = c => [VirtualPortManager.NormalizePortName(c.Get("port"))],
        Summarize = c => $"{c.Get("port", "?")} -> {c.Get("target", "?")}",
    };

    private static DeviceType Bridge() => new()
    {
        Descriptor = new("bridge", "Bridge",
            "Connects two ports of any kind: two real ports (to join two external devices), a virtual and a real port, or two existing virtual ports.",
            [
                .. PortGroup("portA", "Port A", "existing"),
                .. PortGroup("portB", "Port B", "existing"),
                new("signals", "Line wiring", Choice, "auto", SignalModes),
                new("emulateBaud", "Emulate baud rate", Bool, "false"),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(MakePort(c, ctx, "portA"), [MakePort(c, ctx, "portB")], new JunctionOptions
        {
            Signals = c.GetEnum("signals", SignalMode.Auto),
            EmulateBaudRate = c.GetBool("emulateBaud", false),
        }),
        VirtualPorts = c => VirtualIn(c, "portA", "portB"),
        Summarize = c => $"{PortText(c, "portA")} <-> {PortText(c, "portB")}",
    };

    private static IEnumerable<FieldDescriptor> NetPortGroup() => PortGroup("port", "Serial port", "virtual");

    private static DeviceType TcpServer() => new()
    {
        Descriptor = new("tcpserver", "TCP Server",
            "Puts a serial port on the network: clients that connect to the TCP port talk to the serial port.",
            [
                .. NetPortGroup(),
                new("listenAddress", "Listen address", Text, "0.0.0.0", Help: "0.0.0.0 = all interfaces, 127.0.0.1 = this computer only"),
                new("listenPort", "TCP port", Number, "5000", Required: true),
                new("protocol", "Protocol", Choice, "raw", Protocols, "rfc2217 lets clients set baud rate and control lines (Telnet COM Port Control)."),
                new("maxClients", "Maximum clients", Number, "1", Help: "With more than one, data from the port goes to every client."),
                new("extraClients", "When full", Choice, "reject", ["reject", "replaceoldest"]),
                new("signals", "Line wiring", Choice, "auto", SignalModes, "auto: DSR/DCD/CTS on while a client is connected"),
                LogField(),
            ]),
        Build = (c, ctx) =>
        {
            var addr = IPAddress.Parse(c.Get("listenAddress", "0.0.0.0"));
            var tcp = new TcpServerEndpoint(addr, c.GetInt("listenPort", 5000), ProtocolOf(c),
                c.GetInt("maxClients", 1), c.GetEnum("extraClients", ExtraClientPolicy.Reject),
                IsVirtual(c, "port") ? null : c.GetSerial("port"));
            return new DeviceLayout(MakePort(c, ctx, "port"), [tcp], new JunctionOptions { Signals = c.GetEnum("signals", SignalMode.Auto) });
        },
        VirtualPorts = c => VirtualIn(c, "port"),
        Summarize = c => $"{PortText(c, "port")} <- tcp {c.Get("listenAddress", "0.0.0.0")}:{c.Get("listenPort", "?")} {c.Get("protocol", "raw")}",
    };

    private static DeviceType TcpClient() => new()
    {
        Descriptor = new("tcpclient", "TCP Client",
            "Connects a serial port to a remote TCP server (device server, ser2net, another VirtualSerial) and reconnects automatically.",
            [
                .. NetPortGroup(),
                new("host", "Remote host", Text, Required: true),
                new("remotePort", "Remote TCP port", Number, "5000", Required: true),
                new("protocol", "Protocol", Choice, "raw", Protocols, "rfc2217 forwards baud rate and control lines to the server."),
                new("reconnectSeconds", "Reconnect delay (s)", Number, "3"),
                new("signals", "Line wiring", Choice, "auto", SignalModes),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            MakePort(c, ctx, "port"),
            [new TcpClientEndpoint(c.Require("host"), c.GetInt("remotePort", 5000), ProtocolOf(c),
                TimeSpan.FromSeconds(Math.Max(1, c.GetInt("reconnectSeconds", 3))))],
            new JunctionOptions { Signals = c.GetEnum("signals", SignalMode.Auto) }),
        VirtualPorts = c => VirtualIn(c, "port"),
        Summarize = c => $"{PortText(c, "port")} -> tcp {c.Get("host", "?")}:{c.Get("remotePort", "?")} {c.Get("protocol", "raw")}",
    };

    private static DeviceType Udp() => new()
    {
        Descriptor = new("udp", "UDP",
            "Sends serial data as UDP datagrams and turns received datagrams into serial data.",
            [
                .. NetPortGroup(),
                new("localPort", "Local UDP port", Number, "6000", Required: true),
                new("remoteHost", "Remote host", Text, Help: "Leave empty to reply to the last sender."),
                new("remotePort", "Remote UDP port", Number, "6000"),
                new("broadcast", "Allow broadcast", Bool, "false"),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            MakePort(c, ctx, "port"),
            [new UdpEndpoint(c.GetInt("localPort", 6000), c.Get("remoteHost"), c.GetInt("remotePort", 6000), c.GetBool("broadcast", false))],
            new JunctionOptions()),
        VirtualPorts = c => VirtualIn(c, "port"),
        Summarize = c => $"{PortText(c, "port")} <-> udp :{c.Get("localPort", "?")}" +
                         (c.Get("remoteHost").Length > 0 ? $" -> {c.Get("remoteHost")}:{c.Get("remotePort", "?")}" : ""),
    };

    private static DeviceType Pipe() => new()
    {
        Descriptor = new("pipe", "Named Pipe",
            "Connects a serial port to a Windows named pipe, e.g. the COM port of a Hyper-V, VMware or VirtualBox virtual machine.",
            [
                .. NetPortGroup(),
                new("pipeName", "Pipe name", Text, Required: true, Help: @"e.g. \\.\pipe\vm-com1"),
                new("role", "Role", Choice, "client", ["client", "server"], "client: connect to a pipe created by a VM. server: create the pipe."),
                LogField(),
            ]),
        Build = (c, ctx) => new DeviceLayout(
            MakePort(c, ctx, "port"),
            [new NamedPipeEndpoint(c.Require("pipeName"), c.Get("role", "client").Equals("server", StringComparison.OrdinalIgnoreCase))],
            new JunctionOptions()),
        VirtualPorts = c => VirtualIn(c, "port"),
        Summarize = c => $"{PortText(c, "port")} <-> {c.Get("pipeName", "?")} ({c.Get("role", "client")})",
    };

    private static DeviceType Hub() => new()
    {
        Descriptor = new("hub", "Hub (mix anything)",
            "Joins any number of endpoints - virtual ports, existing ports, TCP servers and clients, UDP, pipes - so that " +
            "data from each one goes to all the others. Use it for three or more ports, or to add a TCP port to a pair.",
            [
                new("endpoints", "Endpoints", EndpointList, string.Join("\n", "virtual COM10", "virtual COM11"), Required: true,
                    Help: "One per line: virtual COM10 | existing COM3 baud=9600 | tcpserver 5000 | tcpclient host:port | udp 6000 remote=host:port | pipe \\\\.\\pipe\\name"),
                new("signals", "Line wiring", Choice, "auto", SignalModes,
                    "Each endpoint sees the combined DTR/RTS of all the others (auto = null modem between serial ports)."),
                new("emulateBaud", "Emulate baud rate", Bool, "false"),
                LogField(),
            ]),
        Build = (c, ctx) =>
        {
            var specs = EndpointSpec.ParseList(c.Require("endpoints"));
            if (specs.Count < 2) throw new ArgumentException("A hub needs at least two endpoints");
            var eps = specs.Select(s => s.Create(ctx)).ToList();
            return new DeviceLayout(eps[0], eps.Skip(1).ToList(), new JunctionOptions
            {
                Mesh = true,
                Signals = c.GetEnum("signals", SignalMode.Auto),
                EmulateBaudRate = c.GetBool("emulateBaud", false),
            });
        },
        VirtualPorts = c => EndpointSpec.ParseList(c.Get("endpoints")).Select(s => s.VirtualPortName).OfType<string>(),
        Summarize = c => string.Join(" + ", EndpointSpec.ParseList(c.Get("endpoints"))),
    };
}
