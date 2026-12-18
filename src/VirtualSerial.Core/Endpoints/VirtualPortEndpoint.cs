using System.Buffers.Binary;
using VirtualSerial.Native;
using VirtualSerial.Ports;
using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

/// <summary>
/// The engine side of a virtual COM port provided by the vsport driver. Creates the
/// port when opened and removes it when disposed.
/// </summary>
public sealed class VirtualPortEndpoint : Endpoint
{
    private readonly VirtualPortManager _manager;
    private readonly bool _removeOnDispose;
    private readonly CancellationTokenSource _cts = new();
    private OverlappedFile? _file;
    private Task? _stateLoop;
    private SerialLines _driven;

    public VirtualPortEndpoint(string portName, VirtualPortManager manager, bool removeOnDispose = false)
        : base(VirtualPortManager.NormalizePortName(portName))
    {
        _manager = manager;
        _removeOnDispose = removeOnDispose;
    }

    public string PortName => Name;

    public override SerialLines ObservableLines => SerialLines.Dtr | SerialLines.Rts | SerialLines.Break;
    public override SerialLines ControllableLines => SerialLines.DteInputs;

    public override async Task OpenAsync(CancellationToken ct)
    {
        var instanceId = await Task.Run(() => _manager.EnsurePort(PortName), ct).ConfigureAwait(false);
        var path = await _manager.WaitForControlInterfaceAsync(instanceId, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);

        Exception? last = null;
        for (int i = 0; i < 20 && _file is null; i++)
        {
            try { _file = OverlappedFile.Open(path); }
            catch (Exception ex) { last = ex; await Task.Delay(100, ct).ConfigureAwait(false); }
        }
        if (_file is null) throw new IOException($"Cannot open control channel of {PortName}: {last?.Message}", last);

        var info = new byte[DriverProtocol.InfoSize];
        await _file.IoctlAsync(DriverProtocol.IOCTL_VSP_GET_INFO, ReadOnlyMemory<byte>.Empty, info, ct).ConfigureAwait(false);
        int version = BinaryPrimitives.ReadInt32LittleEndian(info);
        if (version != DriverProtocol.ProtocolVersion)
            throw new NotSupportedException($"vsport driver protocol {version} is not supported (expected {DriverProtocol.ProtocolVersion}).");

        _stateLoop = Task.Run(() => StateLoopAsync(_cts.Token));
    }

    private async Task StateLoopAsync(CancellationToken ct)
    {
        var input = new byte[4];
        var output = new byte[DriverProtocol.StateSize];
        uint last = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(input, last);
                await _file!.IoctlAsync(DriverProtocol.IOCTL_VSP_WAIT_STATE, input, output, ct).ConfigureAwait(false);
                var s = DriverProtocol.ParseState(output);
                last = s.ChangeCounter;
                SetActive(s.AppOpen);
                SetObserved(s.AppOpen ? s.Lines : SerialLines.None);
                if (s.AppOpen) SetObservedSettings(s.Settings);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            RaiseInfo($"state channel failed: {ex.Message}");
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

    public override async Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct)
    {
        var f = _file;
        if (f is null) return;
        mask &= ControllableLines;
        if ((mask & SerialLines.Break) != 0)
        {
            if ((values & SerialLines.Break) != 0 && (_driven & SerialLines.Break) == 0)
                await SendBreakAsync(true, ct).ConfigureAwait(false);
            mask &= ~SerialLines.Break;
        }
        _driven = (_driven & ~mask) | (values & mask);
        var input = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(input, DriverProtocol.LinesToMsr(mask));
        BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(4), DriverProtocol.LinesToMsr(values));
        await f.IoctlAsync(DriverProtocol.IOCTL_VSP_SET_MODEM, input, Memory<byte>.Empty, ct).ConfigureAwait(false);
    }

    public override async Task SendBreakAsync(bool on, CancellationToken ct)
    {
        if (!on || _file is null) return;
        var input = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(input, DriverProtocol.ERROR_BREAK);
        await _file.IoctlAsync(DriverProtocol.IOCTL_VSP_SIGNAL_ERRORS, input, Memory<byte>.Empty, ct).ConfigureAwait(false);
    }

    /// <summary>Reports framing/parity/overrun errors to the application.</summary>
    public async Task SignalErrorsAsync(uint serialErrors, CancellationToken ct)
    {
        if (_file is null) return;
        var input = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(input, serialErrors);
        await _file.IoctlAsync(DriverProtocol.IOCTL_VSP_SIGNAL_ERRORS, input, Memory<byte>.Empty, ct).ConfigureAwait(false);
    }

    public override async Task PurgeAsync(bool rx, bool tx, CancellationToken ct)
    {
        if (_file is null) return;
        var input = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(input, (rx ? DriverProtocol.PURGE_RX : 0) | (tx ? DriverProtocol.PURGE_TX : 0));
        await _file.IoctlAsync(DriverProtocol.IOCTL_VSP_PURGE, input, Memory<byte>.Empty, ct).ConfigureAwait(false);
    }

    public override async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _file?.Dispose();
        if (_stateLoop is not null)
        {
            try { await _stateLoop.ConfigureAwait(false); } catch { }
        }
        _file = null;
        if (_removeOnDispose)
        {
            try { await Task.Run(() => _manager.RemovePort(PortName)).ConfigureAwait(false); }
            catch (Exception ex) { RaiseInfo($"could not remove {PortName}: {ex.Message}"); }
        }
        _cts.Dispose();
    }
}
