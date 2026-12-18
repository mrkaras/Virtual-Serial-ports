using System.Globalization;
using System.Net;
using VirtualSerial.Endpoints;
using VirtualSerial.Network;
using VirtualSerial.Ports;
using VirtualSerial.Serial;

namespace VirtualSerial.Devices;

/// <summary>
/// One endpoint of a hub, written as a line of text:
/// <code>
/// COM10                                   virtual port (same as "virtual COM10")
/// existing COM3 baud=115200 format=8N1 flow=rtscts
/// tcpserver 5000 address=0.0.0.0 protocol=raw maxclients=4 whenfull=replaceoldest
/// tcpclient 192.168.1.50:4001 protocol=rfc2217 reconnect=3
/// udp 6000 remote=192.168.1.255:6000 broadcast=true
/// pipe \\.\pipe\vm-com1 role=server
/// </code>
/// </summary>
public sealed record EndpointSpec(string Kind, string Target, IReadOnlyDictionary<string, string> Options)
{
    public static readonly string[] Kinds = ["virtual", "existing", "tcpserver", "tcpclient", "udp", "pipe"];

    /// <summary>Example lines, one per kind, for help text and editors.</summary>
    public static readonly string[] Examples =
    [
        "virtual COM10",
        "existing COM3 baud=9600 format=8N1 flow=none",
        "tcpserver 5000 address=0.0.0.0 protocol=raw maxclients=1",
        "tcpclient 192.168.1.50:4001 protocol=raw reconnect=3",
        "udp 6000 remote=127.0.0.1:6001",
        @"pipe \\.\pipe\vm-com1 role=client",
    ];

    public static IReadOnlyList<EndpointSpec> ParseList(string text)
    {
        var list = new List<EndpointSpec>();
        foreach (var raw in text.Split(['\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            list.Add(Parse(line));
        }
        return list;
    }

    public static EndpointSpec Parse(string line)
    {
        var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) throw new ArgumentException("Empty endpoint");
        int i = 0;
        string kind;
        if (tokens[0].StartsWith("COM", StringComparison.OrdinalIgnoreCase) && !Kinds.Contains(tokens[0], StringComparer.OrdinalIgnoreCase))
            kind = "virtual";
        else
            kind = tokens[i++].ToLowerInvariant() switch
            {
                "virtual" or "v" => "virtual",
                "existing" or "real" or "serial" or "e" => "existing",
                "tcpserver" or "tcp-server" or "server" or "listen" => "tcpserver",
                "tcpclient" or "tcp-client" or "tcp" or "client" or "connect" => "tcpclient",
                "udp" => "udp",
                "pipe" or "namedpipe" => "pipe",
                "memory" => "memory",
                var k => throw new ArgumentException($"Unknown endpoint kind '{k}' in \"{line}\". Use: {string.Join(", ", Kinds)}"),
            };
        if (i >= tokens.Length) throw new ArgumentException($"\"{line}\": missing {(kind is "tcpserver" or "udp" ? "port number" : kind == "pipe" ? "pipe name" : kind == "tcpclient" ? "host:port" : "port name")}");
        var target = tokens[i++];
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (; i < tokens.Length; i++)
        {
            var kv = tokens[i].Split('=', 2);
            if (kv.Length != 2 || kv[0].Length == 0) throw new ArgumentException($"\"{line}\": expected name=value, got '{tokens[i]}'");
            options[kv[0]] = kv[1];
        }
        var spec = new EndpointSpec(kind, target, options);
        spec.Validate(line);
        return spec;
    }

    private void Validate(string line)
    {
        string[] allowed = Kind switch
        {
            "existing" => ["baud", "format", "flow"],
            "tcpserver" => ["address", "protocol", "maxclients", "whenfull"],
            "tcpclient" => ["protocol", "reconnect"],
            "udp" => ["remote", "broadcast"],
            "pipe" => ["role"],
            _ => [],
        };
        foreach (var k in Options.Keys)
            if (!allowed.Contains(k, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"\"{line}\": unknown option '{k}'" + (allowed.Length > 0 ? $" (use {string.Join(", ", allowed)})" : ""));
        switch (Kind)
        {
            case "tcpserver" or "udp" when !int.TryParse(Target, out var p) || p is < 1 or > 65535:
                throw new ArgumentException($"\"{line}\": '{Target}' is not a port number");
            case "tcpclient" when SplitHostPort(Target) is null:
                throw new ArgumentException($"\"{line}\": use host:port, e.g. 192.168.1.50:4001");
        }
        _ = Kind == "existing" ? SerialSettings() : null;
        if (Kind == "tcpserver") _ = IPAddress.Parse(Opt("address", "0.0.0.0"));
    }

    public string? VirtualPortName => Kind == "virtual" ? VirtualPortManager.NormalizePortName(Target) : null;

    private string Opt(string key, string fallback) => Options.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;

    private NetProtocol Protocol => Enum.TryParse<NetProtocol>(Opt("protocol", "raw"), true, out var p)
        ? p : throw new ArgumentException($"Unknown protocol '{Opt("protocol", "")}' (use raw, telnet or rfc2217)");

    private SerialSettings SerialSettings()
    {
        var cfg = new DeviceConfig();
        cfg.Settings["sBaud"] = Opt("baud", "9600");
        cfg.Settings["sFormat"] = Opt("format", "8N1");
        cfg.Settings["sFlow"] = Opt("flow", "none");
        return cfg.GetSerial("s");
    }

    private static (string Host, int Port)? SplitHostPort(string s)
    {
        int colon = s.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(s.AsSpan(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            return null;
        return (s[..colon].Trim('[', ']'), port);
    }

    public Endpoint Create(DeviceContext ctx) => Kind switch
    {
        "virtual" => new VirtualPortEndpoint(Target, ctx.Ports),
        "existing" => new SerialPortEndpoint(Target, SerialSettings()),
        "tcpserver" => new TcpServerEndpoint(IPAddress.Parse(Opt("address", "0.0.0.0")), int.Parse(Target, CultureInfo.InvariantCulture), Protocol,
            int.Parse(Opt("maxclients", "1"), CultureInfo.InvariantCulture),
            Enum.Parse<ExtraClientPolicy>(Opt("whenfull", "reject"), ignoreCase: true), null),
        "tcpclient" => new TcpClientEndpoint(SplitHostPort(Target)!.Value.Host, SplitHostPort(Target)!.Value.Port, Protocol,
            TimeSpan.FromSeconds(Math.Max(1, int.Parse(Opt("reconnect", "3"), CultureInfo.InvariantCulture)))),
        "udp" => CreateUdp(),
        "pipe" => new NamedPipeEndpoint(Target, Opt("role", "client").Equals("server", StringComparison.OrdinalIgnoreCase)),
        "memory" when ctx.MemoryPorts is not null => ctx.MemoryPorts(Target),
        _ => throw new ArgumentException($"Endpoint kind '{Kind}' is not available"),
    };

    private Endpoint CreateUdp()
    {
        var remote = Opt("remote", "");
        string host = "";
        int port = 0;
        if (remote.Length > 0)
        {
            var hp = SplitHostPort(remote) ?? throw new ArgumentException($"udp remote '{remote}': use host:port");
            (host, port) = hp;
        }
        return new UdpEndpoint(int.Parse(Target, CultureInfo.InvariantCulture), host, port,
            Opt("broadcast", "false").Equals("true", StringComparison.OrdinalIgnoreCase));
    }

    public override string ToString() => Kind switch
    {
        "virtual" => Target,
        "existing" => $"{Target} (existing)",
        "tcpserver" => $"tcp :{Target}",
        "tcpclient" => $"tcp {Target}",
        "udp" => $"udp :{Target}",
        "pipe" => Target,
        _ => $"{Kind} {Target}",
    };
}
