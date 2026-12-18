using System.Collections.Concurrent;
using VirtualSerial.Devices;
using VirtualSerial.Endpoints;
using VirtualSerial.Monitoring;
using VirtualSerial.Protocol;
using VirtualSerial.Serial;
using static VirtualSerial.Core.Tests.TestUtil;

namespace VirtualSerial.Core.Tests;

public class EngineTests
{
    private readonly ConcurrentDictionary<string, MemoryEndpoint> _ports = new(StringComparer.OrdinalIgnoreCase);

    private Engine NewEngine(string? configPath = null) => new(new EngineOptions
    {
        ConfigPath = configPath,
        CleanupStalePorts = false,
        MemoryPorts = name => _ports.GetOrAdd(name, n => RealLike(n)),
    });

    [Fact]
    public void Serial_settings_parse_and_format()
    {
        var s = SerialSettings.Parse("115200 7E2");
        Assert.Equal(115200, s.BaudRate);
        Assert.Equal(7, s.DataBits);
        Assert.Equal(SerialParity.Even, s.Parity);
        Assert.Equal(SerialStopBits.Two, s.StopBits);
        Assert.Equal("115200 7E2", s.ToString());
        Assert.Equal(SerialSettings.Parse("9600,8,N,1"), SerialSettings.Default);
    }

    [Fact]
    public async Task Bridge_of_two_ports_runs_and_monitors_traffic()
    {
        await using var engine = NewEngine();
        var events = new ConcurrentQueue<MonitorEvent>();
        engine.Monitor.Event += events.Enqueue;

        var info = await engine.CreateAsync(new DeviceConfig
        {
            Type = "bridge",
            Settings = { ["portA"] = "COM1", ["portAMode"] = "memory", ["portB"] = "COM2", ["portBMode"] = "memory" },
        });
        Assert.Equal("Running", info.State);
        Assert.Empty(info.VirtualPorts);

        _ports["COM1"].Inject(Ascii("data"));
        Assert.Equal("data", await ReadWrittenStringAsync(_ports["COM2"], 4));
        await WaitUntilAsync(() => events.Any(e => e.Kind == MonitorKind.Data && e.Source == "COM1" && e.Target == "COM2"), "monitor event");
        var data = events.First(e => e.Kind == MonitorKind.Data);
        Assert.Equal(info.Config.Id, data.DeviceId);
        Assert.Contains("64 61 74 61", data.Format());
    }

    [Fact]
    public async Task Validation_rejects_bad_and_conflicting_configs()
    {
        await using var engine = NewEngine();
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateAsync(new DeviceConfig { Type = "nope" }));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateAsync(new DeviceConfig { Type = "pair", Settings = { ["portA"] = "COM10" } }));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateAsync(new DeviceConfig
            { Type = "pair", Settings = { ["portA"] = "COM10", ["portB"] = "com10" } }));
        await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateAsync(new DeviceConfig
            { Type = "tcpserver", Settings = { ["port"] = "COM10", ["listenPort"] = "abc" } }));

        await engine.CreateAsync(new DeviceConfig { Type = "pair", Settings = { ["portA"] = "COM10", ["portB"] = "COM11" } }, start: false);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => engine.CreateAsync(new DeviceConfig
            { Type = "connector", Settings = { ["port"] = "COM11" } }, start: false));
        Assert.Contains("COM11", ex.Message);
    }

    [Fact]
    public async Task Config_is_persisted_and_reloaded()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vsp-test-{Guid.NewGuid():N}.json");
        try
        {
            string id;
            await using (var engine = NewEngine(path))
            {
                var info = await engine.CreateAsync(new DeviceConfig
                {
                    Type = "bridge", Name = "My bridge",
                    Settings = { ["portA"] = "COM1", ["portAMode"] = "memory", ["portB"] = "COM2", ["portBMode"] = "memory", ["signals"] = "none" },
                });
                id = info.Config.Id;
            }
            Assert.True(File.Exists(path));

            await using (var engine = NewEngine(path))
            {
                await engine.LoadAsync();
                var d = Assert.Single(engine.Devices);
                Assert.Equal(id, d.Config.Id);
                Assert.Equal("My bridge", d.Config.Name);
                Assert.Equal("none", d.Config.Get("signals"));
                Assert.Equal(DeviceState.Running, d.State);
                await engine.StopDeviceAsync(id);
                Assert.False(d.Config.Enabled);
            }
            await using (var engine = NewEngine(path))
            {
                await engine.LoadAsync();
                Assert.Equal(DeviceState.Stopped, Assert.Single(engine.Devices).State);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Failed_start_reports_error_state()
    {
        await using var engine = NewEngine();
        // A port that does not exist on any machine.
        await Assert.ThrowsAnyAsync<Exception>(() => engine.CreateAsync(new DeviceConfig
        {
            Type = "bridge",
            Settings = { ["portA"] = "COM249", ["portAMode"] = "existing", ["portB"] = "COM1", ["portBMode"] = "memory" },
        }));
        var d = Assert.Single(engine.Devices);
        Assert.Equal(DeviceState.Error, d.State);
        Assert.NotNull(d.Error);
    }

    [Fact]
    public async Task Control_pipe_round_trip()
    {
        var pipe = "vsp-test-" + Guid.NewGuid().ToString("N");
        await using var engine = NewEngine();
        await using var server = new ControlServer(engine, pipeName: pipe);
        server.Start();
        await using var client = await ControlClient.ConnectAsync(pipe, 5000);

        var info = await client.GetInfoAsync();
        Assert.Equal(ControlProtocol.Version, info.ProtocolVersion);
        var types = await client.ListTypesAsync();
        Assert.Contains(types, t => t.Id == "tcpserver" && t.Fields.Any(f => f.Key == "listenPort"));

        var monitor = new ConcurrentQueue<MonitorEventDto>();
        var changes = new ConcurrentQueue<DeviceInfo>();
        client.MonitorEvent += monitor.Enqueue;
        client.DeviceChanged += changes.Enqueue;
        await client.SubscribeAsync(new SubscribeParams { Monitor = true, Devices = true });

        var created = await client.CreateDeviceAsync(new DeviceConfig
        {
            Type = "bridge",
            Settings = { ["portA"] = "COM1", ["portAMode"] = "memory", ["portB"] = "COM2", ["portBMode"] = "memory" },
        });
        Assert.Equal("Running", created.State);
        var ex = await Assert.ThrowsAsync<ControlException>(() => client.StartDeviceAsync("missing"));
        Assert.Contains("missing", ex.Message);

        _ports["COM2"].Inject([1, 2, 3]);
        await WaitUntilAsync(() => monitor.Any(m => m.Kind == MonitorKind.Data && m.Data is [1, 2, 3]), "monitor event over pipe");
        await WaitUntilAsync(() => changes.Any(c => c.Config.Id == created.Config.Id), "device event over pipe");

        var stopped = await client.StopDeviceAsync(created.Config.Id);
        Assert.Equal("Stopped", stopped.State);
        Assert.Single(await client.ListDevicesAsync());
        await client.DeleteDeviceAsync(created.Config.Id);
        Assert.Empty(await client.ListDevicesAsync());
    }
}
