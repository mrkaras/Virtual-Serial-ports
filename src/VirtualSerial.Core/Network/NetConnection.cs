using System.Buffers;
using System.Threading.Channels;

namespace VirtualSerial.Network;

public enum NetProtocol
{
    /// <summary>Bytes pass through unchanged.</summary>
    Raw,
    /// <summary>Telnet framing (IAC escaping, option negotiation), no port control.</summary>
    Telnet,
    /// <summary>Telnet with RFC 2217 COM-PORT-OPTION: baud rate, lines and break travel over the network.</summary>
    Rfc2217,
}

/// <summary>Byte chunks queued between a producer loop and an endpoint's ReadAsync.</summary>
internal sealed class ChunkQueue
{
    private readonly Channel<byte[]> _channel = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(512) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });
    private ReadOnlyMemory<byte> _pending;

    public ValueTask EnqueueAsync(byte[] chunk, CancellationToken ct) =>
        chunk.Length == 0 ? ValueTask.CompletedTask : _channel.Writer.WriteAsync(chunk, ct);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (_pending.IsEmpty)
        {
            try { _pending = await _channel.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (ChannelClosedException) { return 0; }
        }
        int n = Math.Min(buffer.Length, _pending.Length);
        _pending[..n].CopyTo(buffer);
        _pending = _pending[n..];
        return n;
    }

    public void Complete() => _channel.Writer.TryComplete();
}

/// <summary>A stream connection with optional Telnet / RFC 2217 handling.</summary>
internal sealed class NetConnection : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly TelnetCodec _codec = new();
    private readonly TelnetNegotiator? _negotiator;
    private readonly IDisposable? _owner;

    public NetConnection(Stream stream, string remote, NetProtocol protocol, bool isServer, IDisposable? owner = null)
    {
        _stream = stream;
        _owner = owner;
        Remote = remote;
        Protocol = protocol;
        if (protocol != NetProtocol.Raw) _negotiator = new TelnetNegotiator(isServer, protocol == NetProtocol.Rfc2217);
    }

    public string Remote { get; }
    public NetProtocol Protocol { get; }
    public bool ComPortEnabled => _negotiator?.ComPortEnabled == true;
    public bool Suspended { get; set; }

    /// <summary>RFC 2217 command received: (connection, code, payload).</summary>
    public event Action<NetConnection, byte, byte[]>? ComPortCommand;
    public event Action<NetConnection>? ComPortNegotiated;

    public Task StartAsync(CancellationToken ct) =>
        _negotiator is null ? Task.CompletedTask : SendRawAsync(_negotiator.Initial(), ct);

    /// <summary>Reads until the peer disconnects, delivering payload bytes to <paramref name="onData"/>.</summary>
    public async Task ReadLoopAsync(Func<byte[], CancellationToken, ValueTask> onData, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var data = new ArrayBufferWriter<byte>(16 * 1024);
        var events = new List<TelnetEvent>();
        while (!ct.IsCancellationRequested)
        {
            int n = await _stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) return;
            if (_negotiator is null)
            {
                await onData(buffer.AsSpan(0, n).ToArray(), ct).ConfigureAwait(false);
                continue;
            }
            data.Clear();
            events.Clear();
            _codec.Decode(buffer.AsSpan(0, n), data, events);
            foreach (var ev in events)
            {
                if (ev.Kind == TelnetEventKind.Negotiation)
                {
                    bool before = _negotiator.ComPortEnabled;
                    var reply = _negotiator.Handle(ev);
                    if (reply.Length > 0) await SendRawAsync(reply, ct).ConfigureAwait(false);
                    if (!before && _negotiator.ComPortEnabled) ComPortNegotiated?.Invoke(this);
                }
                else if (ev.Option == TelnetConst.OPT_COMPORT && ev.Payload.Length > 0)
                {
                    ComPortCommand?.Invoke(this, ev.Payload[0], ev.Payload[1..]);
                }
            }
            if (data.WrittenCount > 0) await onData(data.WrittenSpan.ToArray(), ct).ConfigureAwait(false);
        }
    }

    public Task SendDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
        SendRawAsync(_negotiator is null ? data : TelnetCodec.EscapeData(data.Span), ct);

    public async Task SendRawAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task SendComPortAsync(byte[] subnegotiation, CancellationToken ct) =>
        ComPortEnabled ? SendRawAsync(subnegotiation, ct) : Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        try { await _stream.DisposeAsync().ConfigureAwait(false); } catch { }
        _owner?.Dispose();
        _writeLock.Dispose();
    }
}
