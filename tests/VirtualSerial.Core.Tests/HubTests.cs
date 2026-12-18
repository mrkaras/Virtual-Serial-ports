using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using VirtualSerial.Devices;
using VirtualSerial.Endpoints;
using VirtualSerial.Monitoring;
using VirtualSerial.Serial;
using static VirtualSerial.Core.Tests.TestUtil;

namespace VirtualSerial.Core.Tests;

public class HubTests
{
    private readonly ConcurrentDictionary<string, MemoryEndpoint> _ports = new(StringComparer.OrdinalIgnoreCase);

    private Engine NewEngine() => new(new EngineOptions
    {
        ConfigPath = null,
        CleanupStalePorts = false,
        MemoryPorts = name => _ports.GetOrAdd(name, n => VirtualLike(n)),
    });

    [Fact]
    public void Endpoint_specs_parse()
    {
        var list = EndpointSpec.ParseList("COM10\nexisting COM3 baud=115200 flow=rtscts\r\n# comment\ntcpserver 5000 protocol=rfc2217;tcpclient 10.0.0.1:4001\nudp 6000 remote=127.0.0.1:6001\npipe \\\\.\\pipe\\x role=server");
        Assert.Equal(["virtual", "existing", "tcpserver", "tcpclient", "udp", "pipe"], list.Select(s => s.Kind));
        Assert.Equal("COM10", list[0].VirtualPortName);
        Assert.Null(list[1].VirtualPortName);
        Assert.Equal("115200", list[1].Options["baud"]);

        Assert.Throws<ArgumentException>(() => EndpointSpec.Parse("tcpserver notaport"));
        Assert.Throws<ArgumentException>(() => EndpointSpec.Parse("tcpclient hostwithoutport"));
        Assert.Throws<ArgumentException>(() => EndpointSpec.Parse("existing COM3 speed=9600"));
        Assert.Throws<ArgumentException>(() => EndpointSpec.Parse("bogus COM3"));
        foreach (var example in EndpointSpec.Examples) EndpointSpec.Parse(example);
    }

    [Fact]
    public async Task Hub_sends_data_from_every_endpoint_to_all_others()
    {
        await using var engine = NewEngine();
        var info = await engine.CreateAsync(new DeviceConfig
        {
            Type = "hub",
            Settings = { ["endpoints"] = "memory A\nmemory B\nmemory C" },
        });
        Assert.Equal("Running", info.State);

        _ports["A"].Inject(Ascii("from-a"));
        Assert.Equal("from-a", await ReadWrittenStringAsync(_ports["B"], 6));
        Assert.Equal("from-a", await ReadWrittenStringAsync(_ports["C"], 6));

        _ports["C"].Inject(Ascii("from-c"));
        Assert.Equal("from-c", await ReadWrittenStringAsync(_ports["A"], 6));
        Assert.Equal("from-c", await ReadWrittenStringAsync(_ports["B"], 6));
    }

    [Fact]
    public async Task Hub_combines_control_lines_of_the_others()
    {
        await using var engine = NewEngine();
        await engine.CreateAsync(new DeviceConfig
        {
            Type = "hub",
            Settings = { ["endpoints"] = "memory A\nmemory B\nmemory C", ["signals"] = "nullmodem" },
        });
        // Only A raises DTR: B and C see DSR (null modem), A does not see its own line.
        _ports["A"].SetLines(SerialLines.Dtr);
        await WaitUntilAsync(() => (_ports["B"].DrivenLines & SerialLines.Dsr) != 0 && (_ports["C"].DrivenLines & SerialLines.Dsr) != 0, "DSR on B and C");
        Assert.Equal(SerialLines.None, _ports["A"].DrivenLines & SerialLines.Dsr);
    }

    [Fact]
    public async Task Hub_with_tcp_server_joins_a_pair()
    {
        int port = FreeTcpPort();
        await using var engine = NewEngine();
        await engine.CreateAsync(new DeviceConfig
        {
            Type = "hub",
            Settings = { ["endpoints"] = $"memory COM10\nmemory COM11\ntcpserver {port} address=127.0.0.1" },
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await WaitUntilAsync(() => engine.Devices[0].GetInfo().Endpoints.Any(e => e.Kind == "TcpServer" && e.Active), "client connected");

        await stream.WriteAsync(Ascii("net"));
        Assert.Equal("net", await ReadWrittenStringAsync(_ports["COM10"], 3));
        Assert.Equal("net", await ReadWrittenStringAsync(_ports["COM11"], 3));

        _ports["COM10"].Inject(Ascii("app"));
        Assert.Equal("app", await ReadWrittenStringAsync(_ports["COM11"], 3));
        var buf = await ReadExactlyAsync((m, ct) => stream.ReadAsync(m, ct), 3);
        Assert.Equal("app", System.Text.Encoding.ASCII.GetString(buf));
    }

    [Fact]
    public async Task Send_writes_to_the_chosen_endpoint_and_is_monitored()
    {
        await using var engine = NewEngine();
        var events = new ConcurrentQueue<MonitorEvent>();
        engine.Monitor.Event += events.Enqueue;
        var info = await engine.CreateAsync(new DeviceConfig
        {
            Type = "bridge",
            Settings = { ["portA"] = "X1", ["portAMode"] = "memory", ["portB"] = "X2", ["portBMode"] = "memory" },
        });

        await engine.SendDataAsync(info.Config.Id, "X2", Ascii("hi\r\n"));
        Assert.Equal("hi\r\n", await ReadWrittenStringAsync(_ports["X2"], 4));
        Assert.Contains(events, e => e.Kind == MonitorKind.Data && e.Source == "terminal" && e.Target == "X2");
        await Assert.ThrowsAsync<ArgumentException>(() => engine.SendDataAsync(info.Config.Id, "nope", Ascii("x")));
    }

    private static int FreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }
}
