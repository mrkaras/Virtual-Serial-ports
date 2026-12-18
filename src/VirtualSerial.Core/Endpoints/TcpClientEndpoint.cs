using System.Net.Sockets;
using VirtualSerial.Network;
using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

/// <summary>
/// Connects to a remote TCP server (a device server, ser2net, another VirtualSerial...)
/// and reconnects automatically. With RFC 2217, port settings and control lines are
/// forwarded to the server and modem line changes come back.
/// </summary>
public sealed class TcpClientEndpoint : Endpoint
{
    private readonly string _host;
    private readonly int _port;
    private readonly NetProtocol _protocol;
    private readonly TimeSpan _reconnectDelay;
    private readonly ChunkQueue _incoming = new();
    private readonly CancellationTokenSource _cts = new();
    private volatile NetConnection? _conn;
    private Task? _loop;
    private SerialSettings? _desiredSettings;
    private SerialLines _desiredLines = SerialLines.Dtr | SerialLines.Rts;

    public TcpClientEndpoint(string host, int port, NetProtocol protocol, TimeSpan reconnectDelay)
        : base($"tcp://{host}:{port}")
    {
        _host = host;
        _port = port;
        _protocol = protocol;
        _reconnectDelay = reconnectDelay <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : reconnectDelay;
    }

    public override SerialLines ObservableLines =>
        _protocol == NetProtocol.Rfc2217 ? SerialLines.DteInputs : SerialLines.None;
    public override SerialLines ControllableLines =>
        _protocol == NetProtocol.Rfc2217 ? SerialLines.DteOutputs | SerialLines.Break : SerialLines.None;
    public override bool AcceptsSettings => _protocol == NetProtocol.Rfc2217;

    public override Task OpenAsync(CancellationToken ct)
    {
        _loop = Task.Run(() => ConnectLoopAsync(_cts.Token));
        return Task.CompletedTask;
    }

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        bool reported = false;
        while (!ct.IsCancellationRequested)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(_host, _port, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { client.Dispose(); return; }
            catch (Exception ex)
            {
                client.Dispose();
                if (!reported) { RaiseInfo($"cannot connect to {_host}:{_port}: {ex.Message}; retrying"); reported = true; }
                try { await Task.Delay(_reconnectDelay, ct).ConfigureAwait(false); } catch { return; }
                continue;
            }

            reported = false;
            var conn = new NetConnection(client.GetStream(), $"{_host}:{_port}", _protocol, isServer: false, owner: client);
            conn.ComPortCommand += OnServerCommand;
            conn.ComPortNegotiated += c => _ = SendInitialComPortAsync(c, CancellationToken.None);
            _conn = conn;
            RaiseInfo($"connected to {_host}:{_port}");
            SetActive(true);
            try
            {
                await conn.StartAsync(ct).ConfigureAwait(false);
                await conn.ReadLoopAsync((d, t) => _incoming.EnqueueAsync(d, t), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            _conn = null;
            await conn.DisposeAsync().ConfigureAwait(false);
            SetActive(false);
            SetObserved(SerialLines.None);
            if (ct.IsCancellationRequested) return;
            RaiseInfo($"disconnected from {_host}:{_port}; reconnecting");
            try { await Task.Delay(_reconnectDelay, ct).ConfigureAwait(false); } catch { return; }
        }
    }

    private async Task SendInitialComPortAsync(NetConnection c, CancellationToken ct)
    {
        try
        {
            await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_MODEMSTATE_MASK, 0xFF), ct).ConfigureAwait(false);
            if (_desiredSettings is { } s) await SendSettingsAsync(c, s, ct).ConfigureAwait(false);
            await SendLinesAsync(c, SerialLines.Dtr | SerialLines.Rts, _desiredLines, ct).ConfigureAwait(false);
        }
        catch { }
    }

    private void OnServerCommand(NetConnection c, byte code, byte[] p)
    {
        switch (code)
        {
            case Rfc2217.NOTIFY_MODEMSTATE + Rfc2217.SERVER_OFFSET when p.Length >= 1:
                SetObserved(Rfc2217.ModemStateToLines(p[0]));
                break;
            case Rfc2217.NOTIFY_LINESTATE + Rfc2217.SERVER_OFFSET when p.Length >= 1:
                if ((p[0] & Rfc2217.LS_BREAK) != 0) RaiseBreak();
                break;
        }
    }

    private static async Task SendSettingsAsync(NetConnection c, SerialSettings s, CancellationToken ct)
    {
        await c.SendComPortAsync(TelnetCodec.ComPortUInt32(Rfc2217.SET_BAUDRATE, (uint)s.BaudRate), ct).ConfigureAwait(false);
        await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_DATASIZE, (byte)s.DataBits), ct).ConfigureAwait(false);
        await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_PARITY, Rfc2217.ParityToWire(s.Parity)), ct).ConfigureAwait(false);
        await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_STOPSIZE, Rfc2217.StopToWire(s.StopBits)), ct).ConfigureAwait(false);
        byte flow = s.FlowControl switch
        {
            FlowControl.RtsCts => Rfc2217.CTL_FLOW_HARDWARE,
            FlowControl.XonXoff => Rfc2217.CTL_FLOW_XONXOFF,
            FlowControl.DtrDsr => Rfc2217.CTL_FLOW_DSR,
            _ => Rfc2217.CTL_FLOW_NONE,
        };
        await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_CONTROL, flow), ct).ConfigureAwait(false);
    }

    private static async Task SendLinesAsync(NetConnection c, SerialLines mask, SerialLines values, CancellationToken ct)
    {
        if ((mask & SerialLines.Dtr) != 0)
            await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_CONTROL,
                (values & SerialLines.Dtr) != 0 ? Rfc2217.CTL_DTR_ON : Rfc2217.CTL_DTR_OFF), ct).ConfigureAwait(false);
        if ((mask & SerialLines.Rts) != 0)
            await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_CONTROL,
                (values & SerialLines.Rts) != 0 ? Rfc2217.CTL_RTS_ON : Rfc2217.CTL_RTS_OFF), ct).ConfigureAwait(false);
        if ((mask & SerialLines.Break) != 0)
            await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.SET_CONTROL,
                (values & SerialLines.Break) != 0 ? Rfc2217.CTL_BREAK_ON : Rfc2217.CTL_BREAK_OFF), ct).ConfigureAwait(false);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
        await _incoming.ReadAsync(buffer, ct).ConfigureAwait(false);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var c = _conn;
        if (c is null) return;  // not connected: data is dropped, like an unplugged cable
        try { await c.SendDataAsync(data, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    public override async Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        if (_protocol != NetProtocol.Rfc2217) return;
        mask &= ControllableLines;
        _desiredLines = (_desiredLines & ~mask) | (values & mask);
        if (_conn is { } c) await SendLinesAsync(c, mask, values, ct).ConfigureAwait(false);
    }

    public override Task SendBreakAsync(bool on, CancellationToken ct) =>
        SetLinesAsync(SerialLines.Break, on ? SerialLines.Break : SerialLines.None, ct);

    public override async Task ApplySettingsAsync(SerialSettings settings, CancellationToken ct)
    {
        if (_protocol != NetProtocol.Rfc2217 || settings == _desiredSettings) return;
        _desiredSettings = settings;
        if (_conn is { } c) await SendSettingsAsync(c, settings, ct).ConfigureAwait(false);
    }

    public override async Task PurgeAsync(bool rx, bool tx, CancellationToken ct)
    {
        if (_conn is { ComPortEnabled: true } c)
            await c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.PURGE_DATA, (byte)((rx ? 1 : 0) | (tx ? 2 : 0))), ct).ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_conn is { } c) await c.DisposeAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _incoming.Complete();
        _cts.Dispose();
    }
}
