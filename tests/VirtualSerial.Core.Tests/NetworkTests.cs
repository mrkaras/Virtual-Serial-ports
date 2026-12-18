using System.Buffers;
using System.Net;
using System.Net.Sockets;
using VirtualSerial.Endpoints;
using VirtualSerial.Network;
using VirtualSerial.Routing;
using VirtualSerial.Serial;
using static VirtualSerial.Core.Tests.TestUtil;

namespace VirtualSerial.Core.Tests;

public class TelnetCodecTests
{
    [Fact]
    public void Decodes_data_escapes_negotiation_and_subnegotiation_across_chunks()
    {
        var codec = new TelnetCodec();
        var data = new ArrayBufferWriter<byte>();
        var events = new List<TelnetEvent>();
        byte[] stream =
        [
            (byte)'a', 255, 255, (byte)'b',
            255, 251, 44,                       // WILL COM-PORT
            255, 250, 44, 1, 0, 0, 0x25, 0x80, 255, 240,  // SB COMPORT SET-BAUDRATE 9600 SE
            255, 250, 44, 5, 255, 255, 255, 240, // payload with escaped 0xFF
            (byte)'c',
        ];
        foreach (var b in stream) codec.Decode([b], data, events);   // one byte at a time

        Assert.Equal([(byte)'a', 255, (byte)'b', (byte)'c'], data.WrittenSpan.ToArray());
        Assert.Equal(3, events.Count);
        Assert.Equal(TelnetConst.WILL, events[0].Command);
        Assert.Equal([1, 0, 0, 0x25, 0x80], events[1].Payload);
        Assert.Equal([5, 255], events[2].Payload);
    }

    [Fact]
    public void Escape_and_subnegotiation_encoding()
    {
        Assert.Equal([1, 255, 255, 2], TelnetCodec.EscapeData([1, 255, 2]));
        Assert.Equal([255, 250, 44, 1, 0, 1, 0xC2, 0x00, 255, 240], TelnetCodec.ComPortUInt32(1, 115200));
    }

    [Fact]
    public void Negotiator_does_not_loop()
    {
        var server = new TelnetNegotiator(isServer: true, comPort: true);
        server.Initial();
        Assert.Empty(server.Handle(new TelnetEvent(TelnetEventKind.Negotiation, TelnetConst.DO, TelnetConst.OPT_BINARY, [])));
        Assert.Equal([255, 253, 44], server.Handle(new TelnetEvent(TelnetEventKind.Negotiation, TelnetConst.WILL, TelnetConst.OPT_COMPORT, [])));
        Assert.True(server.ComPortEnabled);
        Assert.Equal([255, 254, 24], server.Handle(new TelnetEvent(TelnetEventKind.Negotiation, TelnetConst.WILL, 24, [])));
    }
}

public class TcpTests
{
    private static void Monitor(Monitoring.MonitorKind k, Endpoint s, Endpoint? t, byte[]? d, string? text) { }

    [Fact]
    public async Task Raw_server_and_client_carry_data_between_two_ports()
    {
        // COMa <-> TCP server  ...network...  TCP client <-> COMb
        var portA = VirtualLike("COMA");
        var portB = VirtualLike("COMB");
        var server = new TcpServerEndpoint(IPAddress.Loopback, 0, NetProtocol.Raw);
        await portA.OpenAsync(default);
        await server.OpenAsync(default);
        var client = new TcpClientEndpoint("127.0.0.1", server.LocalPort, NetProtocol.Raw, TimeSpan.FromMilliseconds(200));
        await portB.OpenAsync(default);
        await client.OpenAsync(default);

        await using var j1 = new Junction(portA, [server], new JunctionOptions(), Monitor);
        await using var j2 = new Junction(portB, [client], new JunctionOptions(), Monitor);
        j1.Start();
        j2.Start();
        await WaitUntilAsync(() => server.IsActive && client.IsActive, "connection");

        // Connection raises DSR/DCD/CTS on both virtual ports
        await WaitUntilAsync(() => portA.DrivenLines.HasFlag(SerialLines.Dsr) && portB.DrivenLines.HasFlag(SerialLines.Dsr), "lines");

        portA.Inject(Ascii("ping"));
        Assert.Equal("ping", await ReadWrittenStringAsync(portB, 4));
        var binary = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        portB.Inject(binary);
        Assert.Equal(binary, await ReadWrittenAsync(portA, 256));

        await client.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Rfc2217_forwards_settings_lines_and_modem_state()
    {
        // App on virtual COMB -> TCP client (RFC 2217) -> TCP server (RFC 2217) -> real port COM3
        var real = RealLike("COM3");
        var server = new TcpServerEndpoint(IPAddress.Loopback, 0, NetProtocol.Rfc2217);
        await real.OpenAsync(default);
        await server.OpenAsync(default);
        var app = VirtualLike("COMB");
        var client = new TcpClientEndpoint("127.0.0.1", server.LocalPort, NetProtocol.Rfc2217, TimeSpan.FromMilliseconds(200));
        await app.OpenAsync(default);
        await client.OpenAsync(default);

        await using var j1 = new Junction(real, [server], new JunctionOptions(), Monitor);
        await using var j2 = new Junction(app, [client], new JunctionOptions(), Monitor);
        j1.Start();
        j2.Start();
        await WaitUntilAsync(() => server.IsActive && client.IsActive, "connection");

        var s = new SerialSettings { BaudRate = 57600, DataBits = 7, Parity = SerialParity.Odd, StopBits = SerialStopBits.Two };
        app.SetSettings(s);
        await WaitUntilAsync(() => real.AppliedSettings == s, "settings reach the real port");

        app.SetLines(SerialLines.Dtr);
        await WaitUntilAsync(() => real.DrivenLines == SerialLines.Dtr, "DTR reaches the real port");
        app.SetLines(SerialLines.Dtr | SerialLines.Rts);
        await WaitUntilAsync(() => real.DrivenLines == (SerialLines.Dtr | SerialLines.Rts), "RTS reaches the real port");

        real.SetLines(SerialLines.Cts | SerialLines.Dcd);
        await WaitUntilAsync(() => app.DrivenLines == (SerialLines.Cts | SerialLines.Dcd), "modem state reaches the app");

        app.Inject([0x01, 0xFF, 0x02]);
        Assert.Equal([0x01, 0xFF, 0x02], await ReadWrittenAsync(real, 3));
        real.Inject([0xFF, 0xFF]);
        Assert.Equal([0xFF, 0xFF], await ReadWrittenAsync(app, 2));

        await client.DisposeAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Server_rejects_clients_over_the_limit()
    {
        var server = new TcpServerEndpoint(IPAddress.Loopback, 0, NetProtocol.Raw, maxClients: 1);
        await server.OpenAsync(default);
        using var c1 = new TcpClient();
        await c1.ConnectAsync(IPAddress.Loopback, server.LocalPort);
        await WaitUntilAsync(() => server.ClientCount == 1, "first client");
        using var c2 = new TcpClient();
        await c2.ConnectAsync(IPAddress.Loopback, server.LocalPort);
        var buf = new byte[1];
        using var cts = new CancellationTokenSource(TestUtil.Timeout);
        int n;
        try { n = await c2.GetStream().ReadAsync(buf, cts.Token); }
        catch (IOException) { n = 0; }
        Assert.Equal(0, n);    // closed by server
        Assert.Equal(1, server.ClientCount);
        await server.DisposeAsync();
    }

    [Fact]
    public async Task Udp_endpoints_exchange_datagrams()
    {
        var a = new UdpEndpoint(0, null, 0, false);
        await a.OpenAsync(default);
        // Discover a's port through reflection-free means: bind b to a fixed ephemeral port and send to a.
        using var probe = new UdpClient(0);
        int bPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        probe.Dispose();
        var aPort = GetPort(a);
        var b = new UdpEndpoint(bPort, "127.0.0.1", aPort, false);
        await b.OpenAsync(default);

        await b.WriteAsync(Ascii("udp!"), default);
        var got = await ReadExactlyAsync(a.ReadAsync, 4);
        Assert.Equal("udp!", System.Text.Encoding.ASCII.GetString(got));
        await a.WriteAsync(Ascii("back"), default);   // replies to last sender
        Assert.Equal("back", System.Text.Encoding.ASCII.GetString(await ReadExactlyAsync(b.ReadAsync, 4)));

        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    private static int GetPort(UdpEndpoint ep)
    {
        var field = typeof(UdpEndpoint).GetField("_udp", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var udp = (UdpClient)field.GetValue(ep)!;
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task Named_pipe_server_and_client()
    {
        var name = "vsp-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeEndpoint(name, server: true);
        var client = new NamedPipeEndpoint(name, server: false);
        await server.OpenAsync(default);
        await client.OpenAsync(default);
        await WaitUntilAsync(() => server.IsActive && client.IsActive, "pipe connection");
        await client.WriteAsync(Ascii("pipe"), default);
        Assert.Equal("pipe", System.Text.Encoding.ASCII.GetString(await ReadExactlyAsync(server.ReadAsync, 4)));
        await client.DisposeAsync();
        await server.DisposeAsync();
    }
}
