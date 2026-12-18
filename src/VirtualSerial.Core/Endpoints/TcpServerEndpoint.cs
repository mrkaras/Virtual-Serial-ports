using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using VirtualSerial.Network;
using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

public enum ExtraClientPolicy { Reject, ReplaceOldest }

/// <summary>
/// Listens for TCP clients. Data from any client comes out of the endpoint; data
/// written to it goes to every client. With RFC 2217 the clients can also set the
/// port's baud rate and control lines, and receive modem line changes.
/// </summary>
public sealed class TcpServerEndpoint : Endpoint
{
    private readonly IPAddress _address;
    private readonly int _port;
    private readonly int _maxClients;
    private readonly ExtraClientPolicy _policy;
    private readonly NetProtocol _protocol;
    private readonly ChunkQueue _incoming = new();
    private readonly ConcurrentDictionary<NetConnection, DateTime> _clients = new();
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private SerialSettings _settings;
    private SerialLines _remoteLines;          // DTR/RTS/BREAK set by RFC 2217 clients
    private SerialLines _modemLines;           // CTS/DSR/RI/DCD reported to clients
    private byte _modemMask = 0xFF;

    public TcpServerEndpoint(IPAddress address, int port, NetProtocol protocol, int maxClients = 1,
        ExtraClientPolicy policy = ExtraClientPolicy.Reject, SerialSettings? initialSettings = null)
        : base($"tcp-listen://{address}:{port}")
    {
        _address = address;
        _port = port;
        _protocol = protocol;
        _maxClients = Math.Max(1, maxClients);
        _policy = policy;
        _settings = initialSettings ?? SerialSettings.Default;
    }

    public int ClientCount => _clients.Count;
    public int LocalPort => ((IPEndPoint?)_listener?.LocalEndpoint)?.Port ?? _port;

    public override SerialLines ObservableLines =>
        _protocol == NetProtocol.Rfc2217 ? SerialLines.Dtr | SerialLines.Rts | SerialLines.Break : SerialLines.None;
    public override SerialLines ControllableLines =>
        _protocol == NetProtocol.Rfc2217 ? SerialLines.DteInputs | SerialLines.Break : SerialLines.None;

    public override Task OpenAsync(CancellationToken ct)
    {
        _listener = new TcpListener(_address, _port);
        if (_address.Equals(IPAddress.IPv6Any)) _listener.Server.DualMode = true;
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        RaiseInfo($"listening on {_address}:{LocalPort}");
        return Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) when (ct.IsCancellationRequested) { return; }

            client.NoDelay = true;
            var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
            if (_clients.Count >= _maxClients)
            {
                if (_policy == ExtraClientPolicy.Reject)
                {
                    RaiseInfo($"rejected {remote}: client limit {_maxClients} reached");
                    client.Dispose();
                    continue;
                }
                var oldest = _clients.OrderBy(kv => kv.Value).First().Key;
                RaiseInfo($"dropping {oldest.Remote} for {remote}");
                await DropAsync(oldest).ConfigureAwait(false);
            }
            var conn = new NetConnection(client.GetStream(), remote, _protocol, isServer: true, owner: client);
            _clients[conn] = DateTime.UtcNow;
            conn.ComPortCommand += OnComPortCommand;
            conn.ComPortNegotiated += c => _ = SendModemStateAsync(c, CancellationToken.None);
            _ = Task.Run(() => ServeAsync(conn, ct));
        }
    }

    private async Task ServeAsync(NetConnection conn, CancellationToken ct)
    {
        RaiseInfo($"client connected {conn.Remote}");
        SetActive(true);
        try
        {
            await conn.StartAsync(ct).ConfigureAwait(false);
            await conn.ReadLoopAsync((data, t) => _incoming.EnqueueAsync(data, t), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            await DropAsync(conn).ConfigureAwait(false);
            RaiseInfo($"client disconnected {conn.Remote}");
        }
    }

    private async Task DropAsync(NetConnection conn)
    {
        if (_clients.TryRemove(conn, out _))
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            if (_clients.IsEmpty)
            {
                SetActive(false);
                if (_protocol == NetProtocol.Rfc2217)
                {
                    _remoteLines = SerialLines.None;
                    SetObserved(SerialLines.None);
                }
            }
        }
    }

    private void OnComPortCommand(NetConnection conn, byte code, byte[] p)
    {
        if (_protocol != NetProtocol.Rfc2217) return;
        byte reply = (byte)(code + Rfc2217.SERVER_OFFSET);
        byte[]? response = null;
        switch (code)
        {
            case Rfc2217.SIGNATURE:
                response = TelnetCodec.ComPort(reply, Encoding.ASCII.GetBytes("VirtualSerial"));
                break;
            case Rfc2217.SET_BAUDRATE when p.Length >= 4:
            {
                uint baud = BinaryPrimitives.ReadUInt32BigEndian(p);
                if (baud > 0) UpdateSettings(_settings with { BaudRate = (int)baud });
                response = TelnetCodec.ComPortUInt32(reply, (uint)_settings.BaudRate);
                break;
            }
            case Rfc2217.SET_DATASIZE when p.Length >= 1:
                if (p[0] is >= 5 and <= 8) UpdateSettings(_settings with { DataBits = p[0] });
                response = TelnetCodec.ComPortByte(reply, (byte)_settings.DataBits);
                break;
            case Rfc2217.SET_PARITY when p.Length >= 1:
                if (p[0] is >= 1 and <= 5) UpdateSettings(_settings with { Parity = Rfc2217.ParityFromWire(p[0]) });
                response = TelnetCodec.ComPortByte(reply, Rfc2217.ParityToWire(_settings.Parity));
                break;
            case Rfc2217.SET_STOPSIZE when p.Length >= 1:
                if (p[0] is >= 1 and <= 3) UpdateSettings(_settings with { StopBits = Rfc2217.StopFromWire(p[0]) });
                response = TelnetCodec.ComPortByte(reply, Rfc2217.StopToWire(_settings.StopBits));
                break;
            case Rfc2217.SET_CONTROL when p.Length >= 1:
                response = TelnetCodec.ComPortByte(reply, HandleControl(p[0]));
                break;
            case Rfc2217.SET_MODEMSTATE_MASK when p.Length >= 1:
                _modemMask = p[0];
                response = TelnetCodec.ComPortByte(reply, p[0]);
                break;
            case Rfc2217.SET_LINESTATE_MASK when p.Length >= 1:
                response = TelnetCodec.ComPortByte(reply, p[0]);
                break;
            case Rfc2217.PURGE_DATA when p.Length >= 1:
                RaisePurge(rx: (p[0] & 1) != 0, tx: (p[0] & 2) != 0);
                response = TelnetCodec.ComPortByte(reply, p[0]);
                break;
            case Rfc2217.FLOWCONTROL_SUSPEND:
                conn.Suspended = true;
                break;
            case Rfc2217.FLOWCONTROL_RESUME:
                conn.Suspended = false;
                break;
        }
        if (response is not null) _ = conn.SendComPortAsync(response, CancellationToken.None);
    }

    private byte HandleControl(byte v)
    {
        switch (v)
        {
            case Rfc2217.CTL_FLOW_QUERY:
                return _settings.FlowControl switch
                {
                    FlowControl.XonXoff => Rfc2217.CTL_FLOW_XONXOFF,
                    FlowControl.RtsCts => Rfc2217.CTL_FLOW_HARDWARE,
                    FlowControl.DtrDsr => Rfc2217.CTL_FLOW_DSR,
                    _ => Rfc2217.CTL_FLOW_NONE,
                };
            case Rfc2217.CTL_FLOW_NONE: UpdateSettings(_settings with { FlowControl = FlowControl.None }); return v;
            case Rfc2217.CTL_FLOW_XONXOFF: UpdateSettings(_settings with { FlowControl = FlowControl.XonXoff }); return v;
            case Rfc2217.CTL_FLOW_HARDWARE: UpdateSettings(_settings with { FlowControl = FlowControl.RtsCts }); return v;
            case Rfc2217.CTL_FLOW_DSR: UpdateSettings(_settings with { FlowControl = FlowControl.DtrDsr }); return v;
            case Rfc2217.CTL_BREAK_QUERY: return (_remoteLines & SerialLines.Break) != 0 ? Rfc2217.CTL_BREAK_ON : Rfc2217.CTL_BREAK_OFF;
            case Rfc2217.CTL_BREAK_ON: SetRemote(SerialLines.Break, true); return v;
            case Rfc2217.CTL_BREAK_OFF: SetRemote(SerialLines.Break, false); return v;
            case Rfc2217.CTL_DTR_QUERY: return (_remoteLines & SerialLines.Dtr) != 0 ? Rfc2217.CTL_DTR_ON : Rfc2217.CTL_DTR_OFF;
            case Rfc2217.CTL_DTR_ON: SetRemote(SerialLines.Dtr, true); return v;
            case Rfc2217.CTL_DTR_OFF: SetRemote(SerialLines.Dtr, false); return v;
            case Rfc2217.CTL_RTS_QUERY: return (_remoteLines & SerialLines.Rts) != 0 ? Rfc2217.CTL_RTS_ON : Rfc2217.CTL_RTS_OFF;
            case Rfc2217.CTL_RTS_ON: SetRemote(SerialLines.Rts, true); return v;
            case Rfc2217.CTL_RTS_OFF: SetRemote(SerialLines.Rts, false); return v;
            default: return v;
        }
    }

    private void SetRemote(SerialLines line, bool on)
    {
        _remoteLines = on ? _remoteLines | line : _remoteLines & ~line;
        SetObserved(_remoteLines);
    }

    private void UpdateSettings(SerialSettings s)
    {
        _settings = s;
        SetObservedSettings(s);
    }

    private Task SendModemStateAsync(NetConnection c, CancellationToken ct) =>
        c.SendComPortAsync(TelnetCodec.ComPortByte(Rfc2217.NOTIFY_MODEMSTATE + Rfc2217.SERVER_OFFSET,
            (byte)(Rfc2217.LinesToModemState(_modemLines) & _modemMask)), ct);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
        await _incoming.ReadAsync(buffer, ct).ConfigureAwait(false);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        foreach (var conn in _clients.Keys)
        {
            if (conn.Suspended) continue;
            try { await conn.SendDataAsync(data, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
            {
                await DropAsync(conn).ConfigureAwait(false);
            }
        }
    }

    public override async Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        if (_protocol != NetProtocol.Rfc2217) return;
        if ((mask & SerialLines.Break) != 0 && (values & SerialLines.Break) != 0)
            await SendBreakAsync(true, ct).ConfigureAwait(false);
        var newLines = (_modemLines & ~mask) | (values & mask & SerialLines.DteInputs);
        if (newLines == _modemLines) return;
        _modemLines = newLines;
        foreach (var c in _clients.Keys)
        {
            try { await SendModemStateAsync(c, ct).ConfigureAwait(false); } catch { }
        }
    }

    public override async Task SendBreakAsync(bool on, CancellationToken ct)
    {
        if (_protocol != NetProtocol.Rfc2217 || !on) return;
        var msg = TelnetCodec.ComPortByte(Rfc2217.NOTIFY_LINESTATE + Rfc2217.SERVER_OFFSET, Rfc2217.LS_BREAK);
        foreach (var c in _clients.Keys)
        {
            try { await c.SendComPortAsync(msg, ct).ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>Lets the server report the settings of the port it serves (answers to RFC 2217 queries).</summary>
    public override bool AcceptsSettings => _protocol == NetProtocol.Rfc2217;

    public override Task ApplySettingsAsync(SerialSettings settings, CancellationToken ct)
    {
        _settings = settings;
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var c in _clients.Keys.ToList()) await DropAsync(c).ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        _incoming.Complete();
        _cts.Dispose();
    }
}
