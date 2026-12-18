using VirtualSerial.Serial;

namespace VirtualSerial.Endpoints;

/// <summary>
/// One end of a connection: a virtual port, a real port, a TCP socket, a pipe...
/// <para>
/// Data: <see cref="ReadAsync"/> returns bytes coming <em>out</em> of the endpoint
/// (what an application wrote to a virtual port, what arrived from the network);
/// <see cref="WriteAsync"/> pushes bytes <em>into</em> it.
/// </para>
/// <para>
/// Signals: <see cref="Observed"/> are the control lines this endpoint reports
/// (an application's DTR/RTS on a virtual port, the CTS/DSR/DCD/RI inputs of a real
/// port). <see cref="SetLinesAsync"/> drives the lines it can control.
/// </para>
/// </summary>
public abstract class Endpoint : IAsyncDisposable
{
    private SerialLines _observed;
    private SerialSettings? _observedSettings;
    private bool _active;

    protected Endpoint(string name) => Name = name;

    /// <summary>Display name, e.g. "COM5" or "tcp://0.0.0.0:5000".</summary>
    public string Name { get; }

    /// <summary>Lines this endpoint can report through <see cref="Observed"/>.</summary>
    public virtual SerialLines ObservableLines => SerialLines.None;

    /// <summary>Lines this endpoint accepts through <see cref="SetLinesAsync"/>.</summary>
    public virtual SerialLines ControllableLines => SerialLines.None;

    /// <summary>True if <see cref="ApplySettingsAsync"/> has an effect.</summary>
    public virtual bool AcceptsSettings => false;

    public SerialLines Observed => _observed;

    /// <summary>Settings requested from this side (e.g. by the application using a virtual port).</summary>
    public SerialSettings? ObservedSettings => _observedSettings;

    /// <summary>Something is attached: an app opened the virtual port, a TCP peer is connected...</summary>
    public bool IsActive => _active;

    public event Action<Endpoint>? ObservedChanged;
    public event Action<Endpoint>? SettingsChanged;
    public event Action<Endpoint>? ActiveChanged;
    public event Action<Endpoint>? BreakReceived;
    public event Action<Endpoint, string>? Info;
    /// <summary>The far side of this endpoint asked to purge buffers (rx, tx).</summary>
    public event Action<Endpoint, bool, bool>? PurgeRequested;

    public abstract Task OpenAsync(CancellationToken ct);

    /// <summary>Reads data leaving this endpoint. Returns 0 only when the endpoint is closed for good.</summary>
    public abstract ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);

    /// <summary>Delivers data into this endpoint.</summary>
    public abstract ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    public virtual Task SetLinesAsync(SerialLines mask, SerialLines values, CancellationToken ct) => Task.CompletedTask;

    public virtual Task ApplySettingsAsync(SerialSettings settings, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Starts (true) or ends (false) a break condition toward this endpoint.</summary>
    public virtual Task SendBreakAsync(bool on, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Drops buffered data in either direction, when supported.</summary>
    public virtual Task PurgeAsync(bool rx, bool tx, CancellationToken ct) => Task.CompletedTask;

    public abstract ValueTask DisposeAsync();

    protected void SetObserved(SerialLines lines)
    {
        if (_observed == lines) return;
        _observed = lines;
        ObservedChanged?.Invoke(this);
    }

    protected void SetObservedSettings(SerialSettings? settings)
    {
        if (Equals(_observedSettings, settings)) return;
        _observedSettings = settings;
        SettingsChanged?.Invoke(this);
    }

    protected void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        ActiveChanged?.Invoke(this);
    }

    protected void RaiseBreak() => BreakReceived?.Invoke(this);

    protected void RaiseInfo(string text) => Info?.Invoke(this, text);

    protected void RaisePurge(bool rx, bool tx) => PurgeRequested?.Invoke(this, rx, tx);

    public override string ToString() => Name;
}
