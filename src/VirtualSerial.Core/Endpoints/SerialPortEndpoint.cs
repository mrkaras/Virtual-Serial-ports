using VirtualSerial.Native;
using VirtualSerial.Ports;
using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

/// <summary>
/// An existing COM port (hardware, USB adapter, or another virtual port) opened as
/// an application would open it.
/// </summary>
public sealed class SerialPortEndpoint : Endpoint
{
    private readonly CancellationTokenSource _cts = new();
    private SerialSettings _settings;
    private OverlappedFile? _file;
    private Task? _eventLoop;
    private bool _dtr, _rts, _break;

    public SerialPortEndpoint(string portName, SerialSettings settings)
        : base(VirtualPortManager.NormalizePortName(portName))
    {
        _settings = settings;
    }

    public override SerialLines ObservableLines => SerialLines.DteInputs;
    public override SerialLines ControllableLines => SerialLines.DteOutputs | SerialLines.Break;
    public override bool AcceptsSettings => true;

    public SerialSettings Settings => _settings;

    public override async Task OpenAsync(CancellationToken ct)
    {
        _file = await Task.Run(() => OverlappedFile.Open(@"\\.\" + Name), ct).ConfigureAwait(false);
        var h = _file.Handle;
        Win32.SetupComm(h, 64 * 1024, 64 * 1024);
        var timeouts = new Win32.COMMTIMEOUTS
        {
            ReadIntervalTimeout = uint.MaxValue,
            ReadTotalTimeoutMultiplier = uint.MaxValue,
            ReadTotalTimeoutConstant = 500,
            WriteTotalTimeoutMultiplier = 0,
            WriteTotalTimeoutConstant = 0,
        };
        if (!Win32.SetCommTimeouts(h, ref timeouts)) throw Win32.LastError($"SetCommTimeouts({Name})");
        _dtr = true;
        _rts = true;
        ApplyDcb(_settings);
        Win32.PurgeComm(h, Win32.PURGE_RXCLEAR | Win32.PURGE_TXCLEAR);
        if (!Win32.SetCommMask(h, Win32.EV_CTS | Win32.EV_DSR | Win32.EV_RLSD | Win32.EV_RING | Win32.EV_BREAK | Win32.EV_ERR))
            throw Win32.LastError($"SetCommMask({Name})");
        UpdateModemStatus();
        SetActive(true);
        _eventLoop = Task.Run(() => EventLoopAsync(_cts.Token));
    }

    private void ApplyDcb(SerialSettings s)
    {
        var h = _file!.Handle;
        var dcb = new Win32.DCB { DCBlength = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.DCB>() };
        if (!Win32.GetCommState(h, ref dcb)) throw Win32.LastError($"GetCommState({Name})");
        dcb.BaudRate = (uint)s.BaudRate;
        dcb.ByteSize = (byte)s.DataBits;
        dcb.Parity = (byte)s.Parity;
        dcb.StopBits = (byte)s.StopBits;
        uint flags = Win32.DCB_fBinary | Win32.DCB_fTXContinueOnXoff;
        if (s.Parity != SerialParity.None) flags |= Win32.DCB_fParity;
        uint dtr = _dtr ? Win32.DTR_CONTROL_ENABLE : Win32.DTR_CONTROL_DISABLE;
        uint rts = _rts ? Win32.RTS_CONTROL_ENABLE : Win32.RTS_CONTROL_DISABLE;
        switch (s.FlowControl)
        {
            case FlowControl.RtsCts:
                flags |= Win32.DCB_fOutxCtsFlow;
                rts = Win32.RTS_CONTROL_HANDSHAKE;
                break;
            case FlowControl.DtrDsr:
                flags |= Win32.DCB_fOutxDsrFlow;
                dtr = Win32.DTR_CONTROL_HANDSHAKE;
                break;
            case FlowControl.XonXoff:
                flags |= Win32.DCB_fOutX | Win32.DCB_fInX;
                dcb.XonLim = 2048;
                dcb.XoffLim = 512;
                break;
        }
        flags |= dtr << Win32.DCB_fDtrControlShift;
        flags |= rts << Win32.DCB_fRtsControlShift;
        dcb.Flags = flags;
        dcb.XonChar = 0x11;
        dcb.XoffChar = 0x13;
        if (!Win32.SetCommState(h, ref dcb)) throw Win32.LastError($"SetCommState({Name}, {s})");
        _settings = s;
    }

    private void UpdateModemStatus()
    {
        if (_file is null || !Win32.GetCommModemStatus(_file.Handle, out var ms)) return;
        var lines = SerialLines.None;
        if ((ms & Win32.MS_CTS_ON) != 0) lines |= SerialLines.Cts;
        if ((ms & Win32.MS_DSR_ON) != 0) lines |= SerialLines.Dsr;
        if ((ms & Win32.MS_RING_ON) != 0) lines |= SerialLines.Ri;
        if ((ms & Win32.MS_RLSD_ON) != 0) lines |= SerialLines.Dcd;
        SetObserved(lines);
    }

    private async Task EventLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                uint ev = await _file!.WaitCommEventAsync(ct).ConfigureAwait(false);
                if ((ev & (Win32.EV_CTS | Win32.EV_DSR | Win32.EV_RLSD | Win32.EV_RING)) != 0) UpdateModemStatus();
                if ((ev & (Win32.EV_BREAK | Win32.EV_ERR)) != 0)
                {
                    Win32.ClearCommError(_file.Handle, out var errors, out _);
                    if ((errors & Win32.CE_BREAK) != 0 || (ev & Win32.EV_BREAK) != 0) RaiseBreak();
                    if ((errors & (Win32.CE_FRAME | Win32.CE_RXPARITY | Win32.CE_OVERRUN | Win32.CE_RXOVER)) != 0)
                        RaiseInfo($"line errors 0x{errors:X}");
                }
                if (ev == 0) await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RaiseInfo($"event loop stopped: {ex.Message}");
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var f = _file ?? throw new InvalidOperationException("Not open");
        while (true)
        {
            int n = await f.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n > 0) return n;
            ct.ThrowIfCancellationRequested();
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var f = _file ?? throw new InvalidOperationException("Not open");
        await f.WriteAllAsync(data, ct).ConfigureAwait(false);
    }

    public override Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        var f = _file;
        if (f is null) return Task.CompletedTask;
        if ((mask & SerialLines.Dtr) != 0 && _settings.FlowControl != FlowControl.DtrDsr)
        {
            _dtr = (values & SerialLines.Dtr) != 0;
            Win32.EscapeCommFunction(f.Handle, _dtr ? Win32.SETDTR : Win32.CLRDTR);
        }
        if ((mask & SerialLines.Rts) != 0 && _settings.FlowControl != FlowControl.RtsCts)
        {
            _rts = (values & SerialLines.Rts) != 0;
            Win32.EscapeCommFunction(f.Handle, _rts ? Win32.SETRTS : Win32.CLRRTS);
        }
        if ((mask & SerialLines.Break) != 0)
            return SendBreakAsync((values & SerialLines.Break) != 0, ct);
        return Task.CompletedTask;
    }

    public override Task SendBreakAsync(bool on, CancellationToken ct)
    {
        if (_file is null || _break == on) return Task.CompletedTask;
        _break = on;
        Win32.EscapeCommFunction(_file.Handle, on ? Win32.SETBREAK : Win32.CLRBREAK);
        return Task.CompletedTask;
    }

    public override Task ApplySettingsAsync(SerialSettings settings, CancellationToken ct)
    {
        if (_file is null || settings == _settings) return Task.CompletedTask;
        ApplyDcb(settings);
        RaiseInfo($"settings -> {settings}");
        return Task.CompletedTask;
    }

    public override Task PurgeAsync(bool rx, bool tx, CancellationToken ct)
    {
        if (_file is not null)
            Win32.PurgeComm(_file.Handle, (rx ? Win32.PURGE_RXCLEAR : 0) | (tx ? Win32.PURGE_TXCLEAR : 0));
        return Task.CompletedTask;
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _file?.Dispose();
        if (_eventLoop is not null)
        {
            try { await _eventLoop.ConfigureAwait(false); } catch { }
        }
        _file = null;
        SetActive(false);
        _cts.Dispose();
    }
}
