using System.Diagnostics;
using VirtualSerial.Endpoints;
using VirtualSerial.Routing;
using VirtualSerial.Serial;
using static VirtualSerial.Core.Tests.TestUtil;

namespace VirtualSerial.Core.Tests;

public class JunctionTests
{
    private static void Monitor(Monitoring.MonitorKind k, Endpoint s, Endpoint? t, byte[]? d, string? text) { }

    private static async Task<Junction> StartAsync(Endpoint primary, Endpoint[] members, JunctionOptions? options = null)
    {
        await primary.OpenAsync(default);
        foreach (var m in members) await m.OpenAsync(default);
        var j = new Junction(primary, members, options ?? new JunctionOptions(), Monitor);
        j.Start();
        return j;
    }

    [Fact]
    public async Task Pair_moves_data_both_ways()
    {
        var a = VirtualLike("COM10");
        var b = VirtualLike("COM11");
        await using var j = await StartAsync(a, [b]);

        a.Inject(Ascii("hello"));
        Assert.Equal("hello", await ReadWrittenStringAsync(b, 5));
        b.Inject(Ascii("world!"));
        Assert.Equal("world!", await ReadWrittenStringAsync(a, 6));
        await WaitUntilAsync(() => j.BytesFromPrimary == 5 && j.BytesToPrimary == 6, "byte counters");
    }

    [Fact]
    public async Task Pair_is_wired_as_null_modem()
    {
        var a = VirtualLike("COM10");
        var b = VirtualLike("COM11");
        await using var j = await StartAsync(a, [b]);

        a.SetLines(SerialLines.Dtr);
        await WaitUntilAsync(() => b.DrivenLines == (SerialLines.Dsr | SerialLines.Dcd), "DTR -> DSR+DCD");
        a.SetLines(SerialLines.Dtr | SerialLines.Rts);
        await WaitUntilAsync(() => b.DrivenLines == (SerialLines.Dsr | SerialLines.Dcd | SerialLines.Cts), "RTS -> CTS");
        b.SetLines(SerialLines.Rts);
        await WaitUntilAsync(() => a.DrivenLines == SerialLines.Cts, "reverse RTS -> CTS");
        a.SetLines(SerialLines.None);
        await WaitUntilAsync(() => b.DrivenLines == SerialLines.None, "lines drop");
    }

    [Fact]
    public async Task Break_from_application_reaches_the_other_side()
    {
        var a = VirtualLike("COM10");
        var b = VirtualLike("COM11");
        await using var j = await StartAsync(a, [b]);
        a.SetLines(SerialLines.Break);
        await WaitUntilAsync(() => b.BreaksSent == 1, "break");
    }

    [Fact]
    public async Task Virtual_in_front_of_real_port_is_straight_through_and_follows_settings()
    {
        var app = VirtualLike("COM30");
        var real = RealLike("COM3");
        await using var j = await StartAsync(app, [real]);

        app.SetLines(SerialLines.Dtr | SerialLines.Rts);
        await WaitUntilAsync(() => real.DrivenLines == (SerialLines.Dtr | SerialLines.Rts), "DTR/RTS straight");
        real.SetLines(SerialLines.Cts | SerialLines.Dcd | SerialLines.Ri);
        await WaitUntilAsync(() => app.DrivenLines == (SerialLines.Cts | SerialLines.Dcd | SerialLines.Ri), "inputs straight");

        var s = new SerialSettings { BaudRate = 115200, DataBits = 7, Parity = SerialParity.Even };
        app.SetSettings(s);
        await WaitUntilAsync(() => real.AppliedSettings == s, "settings forwarded");
    }

    [Fact]
    public async Task Two_real_ports_are_crossed()
    {
        var a = RealLike("COM1");
        var b = RealLike("COM2");
        await using var j = await StartAsync(a, [b]);
        a.SetLines(SerialLines.Cts | SerialLines.Dsr);
        await WaitUntilAsync(() => b.DrivenLines == (SerialLines.Rts | SerialLines.Dtr), "CTS->RTS, DSR->DTR");
    }

    [Fact]
    public async Task Lineless_endpoint_raises_DSR_DCD_CTS_while_connected()
    {
        var app = VirtualLike("COM12");
        var net = new MemoryEndpoint("tcp") { StartActive = false };
        await using var j = await StartAsync(app, [net]);
        await Task.Delay(50);
        Assert.Equal(SerialLines.None, app.DrivenLines);
        net.SetIsActive(true);
        await WaitUntilAsync(() => app.DrivenLines == (SerialLines.Dsr | SerialLines.Dcd | SerialLines.Cts), "lines on connect");
        net.SetIsActive(false);
        await WaitUntilAsync(() => app.DrivenLines == SerialLines.None, "lines on disconnect");
    }

    [Fact]
    public async Task Splitter_broadcasts_and_merges()
    {
        var source = RealLike("COM3");
        var m1 = VirtualLike("COM20");
        var m2 = VirtualLike("COM21");
        await using var j = await StartAsync(source, [m1, m2], new JunctionOptions { FirstMemberControls = true });

        source.Inject(Ascii("abc"));
        Assert.Equal("abc", await ReadWrittenStringAsync(m1, 3));
        Assert.Equal("abc", await ReadWrittenStringAsync(m2, 3));
        m2.Inject(Ascii("x"));
        Assert.Equal("x", await ReadWrittenStringAsync(source, 1));
        m1.Inject(Ascii("y"));
        Assert.Equal("y", await ReadWrittenStringAsync(source, 1));

        m2.SetLines(SerialLines.Dtr);
        await Task.Delay(50);
        Assert.Equal(SerialLines.None, source.DrivenLines & SerialLines.Dtr);   // only the first member controls
        m1.SetLines(SerialLines.Dtr);
        await WaitUntilAsync(() => (source.DrivenLines & SerialLines.Dtr) != 0, "first member drives DTR");
    }

    [Fact]
    public async Task Baud_rate_emulation_throttles()
    {
        var a = VirtualLike("COM10");
        var b = VirtualLike("COM11");
        a.SetSettings(new SerialSettings { BaudRate = 9600 });  // ~960 bytes/s at 8N1
        await using var j = await StartAsync(a, [b], new JunctionOptions { EmulateBaudRate = true });

        var sw = Stopwatch.StartNew();
        a.Inject(new byte[480]);
        await ReadWrittenAsync(b, 480);
        Assert.InRange(sw.ElapsedMilliseconds, 350, 3000);
    }

    [Theory]
    [InlineData(SignalMode.NullModem, SerialLines.Dtr, SerialLines.DteInputs, SerialLines.Dsr | SerialLines.Dcd)]
    [InlineData(SignalMode.Straight, SerialLines.Dtr | SerialLines.Cts, SerialLines.DteOutputs, SerialLines.Dtr)]
    [InlineData(SignalMode.Auto, SerialLines.Dtr | SerialLines.Rts, SerialLines.DteOutputs, SerialLines.Dtr | SerialLines.Rts)]
    [InlineData(SignalMode.Auto, SerialLines.Ri | SerialLines.Dcd, SerialLines.DteInputs, SerialLines.Ri | SerialLines.Dcd)]
    [InlineData(SignalMode.None, SerialLines.Dtr, SerialLines.DteInputs, SerialLines.None)]
    public void Signal_map(SignalMode mode, SerialLines source, SerialLines controls, SerialLines expected) =>
        Assert.Equal(expected, SignalMap.Apply(mode, source, controls));
}
